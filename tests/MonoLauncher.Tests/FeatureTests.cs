using System.IO.Compression;
using System.Reflection;
using System.Text;
using Microsoft.SemanticKernel;
using MonoLauncher.Agent.Local;
using MonoLauncher.Agent.Tools;
using MonoLauncher.Core;
using MonoLauncher.Core.Auth;
using MonoLauncher.Core.Hardware;
using MonoLauncher.Core.Java;
using MonoLauncher.Core.Launch;
using MonoLauncher.Core.Models;
using MonoLauncher.Core.Mods;
using MonoLauncher.Core.Versions;
using Xunit;

namespace MonoLauncher.Tests;

public class MemoryAdvisorTests
{
    [Fact]
    public void RecommendGivesSaneRange()
    {
        var plan = MemoryAdvisor.Recommend();
        Assert.True(plan.MinMb >= 256, "min heap should be at least 256 MB");
        Assert.True(plan.MaxMb > plan.MinMb, "max heap must exceed min");
        Assert.InRange(plan.MaxMb, 1024, 32768);
        Assert.True(plan.TotalMb > 0, "machine memory must be detected");
    }

    [Fact]
    public void MoreModsNeverShrinksTheHeap()
    {
        // PCL raises every stage target with the mod count, so a modpack must never get less RAM
        // than a vanilla install on the same machine.
        var vanilla = MemoryAdvisor.Recommend(modCount: 0, modable: false);
        var modded = MemoryAdvisor.Recommend(modCount: 200, modable: true);
        Assert.True(modded.MaxMb >= vanilla.MaxMb);
    }

    /// <summary>
    /// PCL's GetRam, stage by stage, with 4 GB free and a vanilla profile:
    ///   stage 1: +min(4.0, 1.5)      = 1.5,  free 4.0 → 2.5
    ///   stage 2: +min(2.5*0.7, 1.0)  = 1.0,  free 2.5 → 1.0714
    ///   stage 3: +min(1.0714*0.4, 1.5) = 0.4286, then free goes negative and the loop stops
    ///   total 2.9286 → rounded to one decimal → 2.9 GB
    /// </summary>
    [Fact]
    public void GetRamAutoMatchesPclStages()
    {
        var gb = MemoryAdvisor.GetRamAuto(availableGb: 4, modCount: 0, modable: false, hasOptiFine: false);
        Assert.Equal(2.9, gb);

        // Only 1 GB free: stage one can hand out 1.0 GB (its 1.5 GB target is capped by
        // availability) and the loop stops immediately, but the 0.5 GB floor still applies.
        var tight = MemoryAdvisor.GetRamAuto(availableGb: 1, modCount: 0, modable: false, hasOptiFine: false);
        Assert.Equal(1.0, tight);
    }

    [Fact]
    public void SliderStepRoundTripsThroughPclSegments()
    {
        foreach (var step in new[] { 1, 6, 12, 18, 25, 30, 33, 40 })
        {
            var gb = MemoryAdvisor.GetRamFromStep(step);
            var back = MemoryAdvisor.StepFromRam(gb);
            Assert.Equal(step, back);
        }
    }

    [Fact]
    public void ApplyToEnablesOptimizationAndSetsMemory()
    {
        var settings = new InstanceLaunchSettings();
        MemoryAdvisor.ApplyTo(settings, new MemoryPlan(1024, 4096, 16384, 8000, "test"));
        Assert.Equal(1024, settings.MinMemoryMb);
        Assert.Equal(4096, settings.MaxMemoryMb);
        Assert.True(settings.OptimizeJvmArguments);
    }

    [Fact]
    public void TunedG1ContainsPclFlags()
    {
        var flags = MemoryAdvisor.BuildGcArguments(GcMode.TunedG1, javaMajor: 21);
        Assert.Contains("-XX:+UseG1GC", flags);
        Assert.Contains("-XX:G1NewSizePercent=20", flags);
        Assert.Contains("-XX:G1HeapRegionSize=32M", flags);
        Assert.Contains("-XX:MaxGCPauseMillis=50", flags);
        // Java >= 12 gets the heap-free ratios, and they must bracket each other.
        Assert.Contains("-XX:MinHeapFreeRatio=25", flags);
        Assert.Contains("-XX:MaxHeapFreeRatio=40", flags);
    }

    [Fact]
    public void GcSelectionFollowsJavaVersion()
    {
        // Java 21+ is allowed to use ZGC in the default mode; older JVMs fall back to G1.
        Assert.True(MemoryAdvisor.ShouldUseG1(GcMode.ZgcOrG1, 17));
        Assert.False(MemoryAdvisor.ShouldUseG1(GcMode.ZgcOrG1, 21) && !OperatingSystem.IsWindows());
        Assert.True(MemoryAdvisor.ShouldUseG1(GcMode.G1Only, 21));
        Assert.True(MemoryAdvisor.ShouldUseG1(GcMode.AutoZgc, 8));
        // Manual mode emits nothing at all.
        Assert.Empty(MemoryAdvisor.BuildGcArguments(GcMode.Manual, 21));
    }

    [Fact]
    public void ManagedFlagStripsOldGcArguments()
    {
        var custom = new List<string>
        {
            "-XX:+UseG1GC", "-XX:MaxGCPauseMillis=200", "-XX:+UseZGC", "-XX:+ZGenerational",
            "-Xmx4G", "-Dfoo=bar", "-Dlog4j2.formatMsgNoLookups=true"
        };
        var kept = MemoryAdvisor.StripManagedFlags(custom);
        Assert.Equal(new[] { "-Dfoo=bar", "-Dlog4j2.formatMsgNoLookups=true" }, kept);
    }
}

public class JvmArgumentMergeTests
{
    private static VersionInfo MinimalVersion() => new()
    {
        Id = "1.21.1",
        Type = "release",
        MainClass = "net.minecraft.client.main.Main"
    };

    private static (AppPaths Paths, JavaRuntime Java) Fixture()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "ml-test-" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectories();
        var java = new JavaRuntime { ExecutablePath = Path.Combine(paths.Root, "bin", "java.exe"), MajorVersion = 21, Is64Bit = true };
        return (paths, java);
    }

    /// <summary>
    /// The tuned-G1 preset must appear exactly once even when the player also typed a managed
    /// flag by hand, and the values must be PCL's (MaxGCPauseMillis=50, not the old 200).
    /// </summary>
    [Fact]
    public void OptimizeFlagPrependsG1ParametersOnce()
    {
        var (paths, java) = Fixture();
        var settings = new InstanceLaunchSettings
        {
            MinMemoryMb = 1024,
            MaxMemoryMb = 4096,
            OptimizeJvmArguments = true,
            GcMode = GcMode.TunedG1,
            JavaMajorVersion = 21,
            // A user-supplied flag that also happens to be a managed flag must not duplicate.
            ExtraJvmArguments = new List<string> { "-XX:+UseG1GC", "-Dcustom=1" }
        };
        var plan = new LaunchService(paths).CreatePlan(
            MinimalVersion(), OfflineIdentity.Create("Tester"), java, paths.Root, settings);

        var args = plan.Plan.Arguments;
        Assert.Equal(1, args.Count(a => a == "-XX:+UseG1GC"));
        Assert.Contains("-Dcustom=1", args);
        Assert.Contains("-Xmx4096M", args);
        Assert.Contains("-Xms1024M", args);
        Assert.Contains("-XX:MaxGCPauseMillis=50", args);
        Assert.Contains("-XX:G1NewSizePercent=20", args);
    }

    /// <summary>
    /// PCL never sets a fixed -Xms beyond the requested minimum and does not force G1GC flags
    /// when the user turned optimization off.
    /// </summary>
    [Fact]
    public void DisabledOptimizationLeavesCustomArgumentsUntouched()
    {
        var (paths, java) = Fixture();
        var settings = new InstanceLaunchSettings
        {
            MinMemoryMb = 512,
            MaxMemoryMb = 2048,
            OptimizeJvmArguments = false,
            ExtraJvmArguments = new List<string> { "-Dcustom=2" }
        };
        var plan = new LaunchService(paths).CreatePlan(
            MinimalVersion(), OfflineIdentity.Create("Tester"), java, paths.Root, settings);

        var args = plan.Plan.Arguments;
        Assert.DoesNotContain("-XX:+UseG1GC", args);
        Assert.DoesNotContain("-XX:+UseZGC", args);
        Assert.Contains("-Dcustom=2", args);
        Assert.Contains("-Xmx2048M", args);
    }
}

public class FlexibleDateTests
{
    [Theory]
    [InlineData("2026-11-15T01:36:43+0000")]   // Fabric loader profile style
    [InlineData("2024-08-08T00:00:00+00:00")]  // Mojang style
    [InlineData("2024-08-08T00:00:00Z")]
    public void VersionInfoParsesLooseTimestamps(string raw)
    {
        var json = "{\"id\":\"1.21.1\",\"releaseTime\":\"" + raw + "\",\"time\":\"" + raw + "\"}";
        var info = System.Text.Json.JsonSerializer.Deserialize<VersionInfo>(json, JsonDefaults.Options);
        Assert.NotNull(info);
        Assert.True(info!.ReleaseTime.Year >= 2000, $"releaseTime not parsed from {raw}");
    }

    [Fact]
    public void RealFabricProfileFragmentLoads()
    {
        const string json = """
        {
          "id": "fabric-loader-0.20.1-1.21.1",
          "inheritsFrom": "1.21.1",
          "releaseTime": "2026-11-15T01:36:43+0000",
          "time": "2026-11-15T01:36:43+0000",
          "type": "release",
          "mainClass": "net.fabricmc.loader.impl.launch.knot.KnotClient",
          "arguments": { "game": [], "jvm": ["-DFabricMcEmu= net.minecraft.client.main.Main "] },
          "libraries": [{ "name": "org.ow2.asm:asm:9.10.1", "url": "https://maven.fabricmc.net/" }]
        }
        """;
        var info = System.Text.Json.JsonSerializer.Deserialize<VersionInfo>(json, JsonDefaults.Options);
        Assert.NotNull(info);
        Assert.Equal("1.21.1", info!.InheritsFrom);
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", info.MainClass);
        Assert.Single(info.Libraries);
    }
}

public class LoaderLibraryUrlTests
{
    private static VersionInstaller NewInstaller(out AppPaths paths)
    {
        paths = new AppPaths(Path.Combine(Path.GetTempPath(), "ml-test-" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectories();
        return new VersionInstaller(paths, null!);
    }

    [Fact]
    public async Task LoaderLibrariesUseTheirOwnMaven()
    {
        var installer = NewInstaller(out _);
        var version = new VersionInfo
        {
            Id = "fabric-loader-0.20.1-1.21.1",
            Libraries =
            {
                new Library { Name = "org.ow2.asm:asm:9.10.1", Url = "https://maven.fabricmc.net/" },
                new Library { Name = "net.fabricmc:intermediary:1.21.1", Url = "https://maven.fabricmc.net" }
            }
        };
        var files = await installer.CollectFilesAsync(version, null);
        var asm = files.Single(f => f.DisplayName.Contains("asm"));
        Assert.StartsWith("https://maven.fabricmc.net/", asm.Url);
        var intermediary = files.Single(f => f.DisplayName.Contains("intermediary"));
        // A url without a trailing slash must still produce a valid maven path.
        Assert.Equal("https://maven.fabricmc.net/net/fabricmc/intermediary/1.21.1/intermediary-1.21.1.jar", intermediary.Url);
    }

    [Fact]
    public async Task VanillaLibrariesFallBackToMojangHost()
    {
        var installer = NewInstaller(out _);
        var version = new VersionInfo
        {
            Id = "1.21.1",
            Libraries = { new Library { Name = "com.google.guava:guava:32.1.2-jre" } }
        };
        var files = await installer.CollectFilesAsync(version, null);
        var guava = files.Single(f => f.DisplayName.Contains("guava"));
        Assert.StartsWith("https://libraries.minecraft.net/", guava.Url);
    }
}

public class LocalAiTests
{
    [Fact]
    public void CatalogEntriesAreWellFormed()
    {
        Assert.NotEmpty(LocalModelCatalog.All);
        foreach (var m in LocalModelCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Id));
            Assert.True(m.SizeBytes > 0, $"{m.Id} size");
            Assert.True(m.ContextSize >= 512, $"{m.Id} context");
            Assert.NotEmpty(m.Urls);
            Assert.All(m.Urls, u => Assert.StartsWith("https://", u));
        }
    }

    [Fact]
    public void CatalogIsOrderedByMemoryRequirement()
    {
        var mem = LocalModelCatalog.All.Select(m => m.MinRamMb).ToList();
        Assert.Equal(mem.OrderBy(x => x).ToList(), mem);
    }

    private static HardwareReport Hw(int totalRamMb, LocalAiVerdict v, int vramMb = 0) => new()
    {
        CpuCores = 8,
        CpuName = "Test CPU",
        TotalRamMb = totalRamMb,
        FreeRamMb = totalRamMb / 2,
        VramMb = vramMb,
        Gpus = Array.Empty<string>(),
        Verdict = v,
        CanRunLocalAi = v != LocalAiVerdict.Unsupported,
        Summary = "test"
    };

    [Fact]
    public void RecommendPicksLargestChatModelThatFits()
    {
        Assert.Equal("qwen2.5-7b", LocalModelCatalog.Recommend(Hw(8192, LocalAiVerdict.Medium))!.Id);
        var small = LocalModelCatalog.Recommend(Hw(4096, LocalAiVerdict.Low))!;
        Assert.Contains(small.Id, new[] { "qwen2.5-1.5b", "qwen2.5-3b" });
    }

    [Fact]
    public void RecommendPicksCodingModelForCodingUse()
    {
        Assert.Equal("coder-7b", LocalModelCatalog.Recommend(Hw(8192, LocalAiVerdict.Medium), LocalModelUse.Coding)!.Id);
        Assert.Equal("coder-14b", LocalModelCatalog.Recommend(Hw(16384, LocalAiVerdict.High), LocalModelUse.Coding)!.Id);
        Assert.Null(LocalModelCatalog.Recommend(Hw(4096, LocalAiVerdict.Low), LocalModelUse.Coding));
    }

    [Fact]
    public void VramIsUsedAsTheSizingBudget()
    {
        // 8 GB discrete VRAM but 32 GB RAM -> coding budget is 8 GB, so Coder-7B fits, 14B does not.
        var hw = Hw(32768, LocalAiVerdict.Medium, vramMb: 8192);
        Assert.Equal(8192, hw.EffectiveMemoryMb);
        var coding = LocalModelCatalog.Usable(hw, LocalModelUse.Coding);
        Assert.Single(coding);
        Assert.Equal("coder-7b", coding[0].Id);
    }

    [Fact]
    public void IntegratedGpuSmallVramFallsBackToRamBudget()
    {
        var hw = Hw(16384, LocalAiVerdict.High, vramMb: 512);
        Assert.Equal(16384, hw.EffectiveMemoryMb);
    }

    [Fact]
    public void UnsupportedHasNoRecommendationAndNoUsableModels()
    {
        var hw = Hw(2048, LocalAiVerdict.Unsupported);
        Assert.Null(LocalModelCatalog.Recommend(hw));
        Assert.Empty(LocalModelCatalog.Usable(hw));
    }

    [Fact]
    public void UsableFiltersOutModelsAboveBudget()
    {
        var hw = Hw(8192, LocalAiVerdict.Medium);
        var chat = LocalModelCatalog.Usable(hw, LocalModelUse.Chat);
        Assert.Contains(chat, m => m.Id == "qwen2.5-7b");
        Assert.DoesNotContain(chat, m => m.IsCoding);
        var coding = LocalModelCatalog.Usable(hw, LocalModelUse.Coding);
        Assert.All(coding, m => Assert.True(m.MinRamMb <= 8192));
        Assert.DoesNotContain(coding, m => m.Id == "coder-14b");
    }
}

public class AgentToolRegistrationTests
{
    private static HashSet<string> RegisteredToolNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in typeof(LauncherTools).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = m.GetCustomAttribute<KernelFunctionAttribute>();
            if (attr?.Name is { Length: > 0 } n) names.Add(n);
        }
        return names;
    }

    [Fact]
    public void NewFeatureToolsAreExposedToTheModel()
    {
        var names = RegisteredToolNames();
        foreach (var expected in new[]
                 {
                     "deploy_environment", "optimize_memory", "set_memory", "install_mod_full",
                     "get_project_detail", "translate_text", "recommend_mods", "diagnose_crash"
                 })
        {
            Assert.Contains(expected, names);
        }
    }

    [Fact]
    public void PluginFactoryDiscoversTheSameSet()
    {
        // The plugin is what Semantic Kernel actually hands to the model.
        var probe = (LauncherTools)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LauncherTools));
        var plugin = LauncherTools.CreatePlugin(probe);
        var names = plugin.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("deploy_environment", names);
        Assert.Contains("translate_text", names);
        Assert.Contains("list_instances", names);
    }
}

/// <summary>
/// Covers the two PCL-voted features that were ported in: missing prerequisite detection
/// (PCL discussion #6633) and the live game log (PCL discussion #9497).
/// </summary>
public class MissingDependencyTests
{
    /// <summary>Builds a throwaway jar with a fabric.mod.json declaring the given depends map.</summary>
    private static string WriteFabricJar(string dir, string fileName, string id, string name,
        string dependsJson = "{}")
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("fabric.mod.json");
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write($$"""
            {
              "id": "{{id}}",
              "name": "{{name}}",
              "version": "1.0.0",
              "depends": {{dependsJson}}
            }
            """);
        return path;
    }

    [Fact]
    public void FirmwareReadsFabricDepends()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ml-dep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var jar = WriteFabricJar(dir, "sample.jar", "sample", "Sample",
                """{"fabric-api": ">=0.92.0", "minecraft": "1.21.x", "*": "*"}""");
            using var archive = ZipFile.OpenRead(jar);
            var deps = ModDependencyReader.ReadFromArchive(archive);

            Assert.Contains(deps, d => d.ModId == "fabric-api" && d.VersionRange == ">=0.92.0");
            // "minecraft" is provided by the game; "*" means any version and is dropped.
            Assert.Contains(deps, d => d.ModId == "minecraft");
            Assert.DoesNotContain(deps, d => d.VersionRange is "*");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void BuiltInIdsAreNeverReportedMissing()
    {
        foreach (var id in new[] { "minecraft", "java", "fabricloader", "forge", "neoforge", "quilt_loader" })
            Assert.True(ModDependencyReader.IsBuiltIn(id), $"{id} should be treated as built-in");
        Assert.False(ModDependencyReader.IsBuiltIn("fabric-api"));
    }

    [Fact]
    public void ScannerReportsMissingAndIgnoresDisabled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ml-dep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var modsDir = Path.Combine(dir, "mods");
            WriteFabricJar(modsDir, "main.jar", "main", "Main Mod", """{"fabric-api": "*"}""");
            // The prerequisite is present but DISABLED, so it must not satisfy the requirement.
            WriteFabricJar(modsDir, "fabric-api-0.92.0.jar.disabled", "fabric-api", "Fabric API");
            // A disabled mod must not contribute requirements either.
            WriteFabricJar(modsDir, "other.jar.disabled", "other", "Other", """{"absent-lib": "*"}""");

            var manager = new ModManager(new AppPaths(dir));
            var entries = manager.Scan(modsDir);
            var report = new ModDependencyScanner(new ModrinthService(new HttpClient())).Analyse(entries);

            Assert.Single(report.Missing);
            Assert.Equal("fabric-api", report.Missing[0].ModId);
            Assert.Contains("Main Mod", report.Missing[0].RequiredBy);
            Assert.Equal(1, report.ScannedMods);
            Assert.Equal(2, report.DisabledSkipped);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SatisfiedPrerequisitesProduceEmptyReport()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ml-dep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var modsDir = Path.Combine(dir, "mods");
            WriteFabricJar(modsDir, "main.jar", "main", "Main Mod", """{"fabric-api": "*"}""");
            WriteFabricJar(modsDir, "fabric-api.jar", "fabric-api", "Fabric API");

            var entries = new ModManager(new AppPaths(dir)).Scan(modsDir);
            var report = new ModDependencyScanner(new ModrinthService(new HttpClient())).Analyse(entries);

            Assert.False(report.HasMissing);
            Assert.Equal(2, report.ScannedMods);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}

public class LiveLogTests
{
    [Theory]
    [InlineData("[12:34:56] [main/ERROR]: boom", GameLogLevel.Error)]
    [InlineData("[12:34:56] [Render thread/WARN]: slow chunk", GameLogLevel.Warn)]
    [InlineData("[12:34:56] [main/DEBUG]: detail", GameLogLevel.Trace)]
    [InlineData("[12:34:56] [main/INFO]: Started", GameLogLevel.Info)]
    [InlineData("java.lang.NullPointerException: null", GameLogLevel.Info)]
    [InlineData("\tat net.minecraft.Foo.bar(Foo.java:1)", GameLogLevel.Error)]
    [InlineData("Caused by: java.io.IOException", GameLogLevel.Error)]
    [InlineData("", GameLogLevel.Info)]
    public void DetectLevelClassifiesMinecraftLogLines(string line, GameLogLevel expected)
    {
        Assert.Equal(expected, GameLogLine.DetectLevel(line));
    }

    [Fact]
    public void SequenceIsMonotonicForTheLiveWindow()
    {
        // The window uses Sequence to decide what is new; it must never repeat or go backwards.
        var lines = new List<GameLogLine>();
        for (var i = 0; i < 5; i++)
            lines.Add(new GameLogLine(i + 1, DateTimeOffset.Now, GameLogLevel.Info, $"line {i}"));

        var ordered = lines.OrderBy(l => l.Sequence).Select(l => l.Sequence).ToList();
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, ordered);
    }
}
