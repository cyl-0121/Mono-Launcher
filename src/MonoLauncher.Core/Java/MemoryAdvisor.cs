using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MonoLauncher.Core.Launch;

namespace MonoLauncher.Core.Java;

/// <summary>Recommended heap sizing for one machine.</summary>
public sealed record MemoryPlan(
    int MinMb,
    int MaxMb,
    int TotalMb,
    int FreeMb,
    string Note,
    int ModCount = 0,
    int JavaMajor = 0,
    IReadOnlyList<string>? GcArguments = null)
{
    public string TotalText => $"{TotalMb / 1024.0:0.0} GB";
    public string FreeText => $"{FreeMb / 1024.0:0.0} GB";
    public string MaxText => MaxMb >= 1024 ? $"{MaxMb / 1024.0:0.#} GB" : $"{MaxMb} MB";
}

/// <summary>Which JVM garbage collector the launcher asks for. Mirrors PCL's "LaunchAdvanceGC".</summary>
public enum GcMode
{
    /// <summary>0 — Generational ZGC on Java 21+, plain ZGC on 15–20, G1GC below 15.</summary>
    AutoZgc = 0,
    /// <summary>1 — Generational ZGC on Java 21+, G1GC below 21.</summary>
    ZgcOrG1 = 1,
    /// <summary>2 — G1GC only.</summary>
    G1Only = 2,
    /// <summary>3 — Do not specify; the player supplies their own flags.</summary>
    Manual = 3,
    /// <summary>4 — Tuned G1GC (the "优化的 G1GC" preset).</summary>
    TunedG1 = 4
}

/// <summary>
/// Memory sizing and GC flags, ported from Plain Craft Launcher 2.
///
/// Two things are taken over verbatim from PCL:
///  • the heap sizing algorithm — <c>PageInstanceSetup.GetRam</c> / <c>PageSetupLaunch.GetRam</c>
///    (a four-stage pre-allocation driven by *available* physical memory and the mod count);
///  • the GC argument decision — <c>ModLaunch.McLaunchArgumentsJvm</c> lines 1321-1369
///    (generation-aware ZGC / G1GC selection plus PCL's exact flag sets).
///
/// PCL deliberately does **not** set -Xms: forcing a large initial heap makes Minecraft grab
/// the memory up front and slows down startup on machines that are short on free RAM. This port
/// keeps that behaviour and only emits -Xmx.
/// </summary>
public static class MemoryAdvisor
{
    /// <summary>Reads total/free physical memory on Windows (falls back to GC info).</summary>
    public static (int TotalMb, int FreeMb) GetMachineMemory()
    {
        long totalBytes, freeBytes;
        if (OperatingSystem.IsWindows() && TryGetGlobalMemory(out var total, out var free))
        {
            totalBytes = total;
            freeBytes = free;
        }
        else
        {
            totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            freeBytes = totalBytes / 2; // no cheap portable free-memory probe; assume half free
        }
        return (Math.Max(0, (int)(totalBytes / 1024 / 1024)), Math.Max(0, (int)(freeBytes / 1024 / 1024)));
    }

    private static bool TryGetGlobalMemory(out long totalBytes, out long freeBytes)
    {
        totalBytes = freeBytes = 0;
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(status)) return false;
            totalBytes = (long)status.ullTotalPhys;
            freeBytes = (long)status.ullAvailPhys;
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private sealed class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailableVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buffer);

    // ---------------------------------------------------------------- PCL GetRam

    /// <summary>Mods directory entries PCL counts: .jar / .zip / .litemod.</summary>
    public static int CountInstalledMods(string? modsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modsDirectory) || !Directory.Exists(modsDirectory)) return 0;
        try
        {
            return Directory.EnumerateFiles(modsDirectory).Count(f =>
            {
                var ext = Path.GetExtension(f);
                return ext.Equals(".jar", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".litemod", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Direct port of PCL's <c>GetRam</c> auto branch. Returns the heap size in GB.
    /// <paramref name="availableGb"/> must be *available* (free) physical memory, not total —
    /// that is what makes PCL leave room for the rest of the system.
    /// </summary>
    /// <param name="modable">Instance can load mods (Fabric / Quilt / Forge / NeoForge / LiteLoader).</param>
    /// <param name="hasOptiFine">Version carries OptiFine.</param>
    public static double GetRamAuto(double availableGb, int modCount, bool modable, bool hasOptiFine)
    {
        // PCL rounds availability down to 0.1 GB before it starts.
        var ramAvailable = Math.Round(Math.Max(0, availableGb) * 10) / 10;

        double ramMinimum, target1, target2, target3;
        if (modable)
        {
            // Division stays in floating point exactly like VB's "/" operator.
            ramMinimum = 0.5 + modCount / 150.0;
            target1 = 1.5 + modCount / 90.0;
            target2 = 2.7 + modCount / 50.0;
            target3 = 4.5 + modCount / 25.0;
        }
        else if (hasOptiFine)
        {
            ramMinimum = 0.5;
            target1 = 1.5;
            target2 = 3;
            target3 = 5;
        }
        else
        {
            ramMinimum = 0.5;
            target1 = 1.5;
            target2 = 2.5;
            target3 = 4;
        }

        var give = 0.0;

        // Stage 1: 0 → T1 at 100% of what is free.
        var delta = target1;
        give += Math.Min(ramAvailable, delta);
        ramAvailable -= delta;
        if (ramAvailable >= 0.1)
        {
            // Stage 2: T1 → T2 at 70%.
            delta = target2 - target1;
            give += Math.Min(ramAvailable * 0.7, delta);
            ramAvailable -= delta / 0.7;
            if (ramAvailable >= 0.1)
            {
                // Stage 3: T2 → T3 at 40%.
                delta = target3 - target2;
                give += Math.Min(ramAvailable * 0.4, delta);
                ramAvailable -= delta / 0.4;
                if (ramAvailable >= 0.1)
                {
                    // Stage 4: T3 → T3*2 at 15%.
                    delta = target3;
                    give += Math.Min(ramAvailable * 0.15, delta);
                    ramAvailable -= delta / 0.15;
                }
            }
        }

        // Never go below the floor PCL guarantees.
        return Math.Round(Math.Max(give, ramMinimum), 1);
    }

    /// <summary>
    /// The manual slider's value → GB mapping (PCL <c>GetRam</c> else-branch).
    /// <paramref name="step"/> is the slider position, 1-based, exactly as PCL stores it.
    /// </summary>
    public static double GetRamFromStep(int step) => step switch
    {
        <= 12 => step * 0.1 + 0.3,
        <= 25 => (step - 12) * 0.5 + 1.5,
        <= 33 => (step - 25) * 1 + 8,
        _ => (step - 33) * 2 + 16
    };

    /// <summary>Inverse of <see cref="GetRamFromStep"/>: GB → slider step (PCL's segment widths).</summary>
    public static int StepFromRam(double gigabytes)
    {
        var ram = Math.Max(0, gigabytes);
        return ram switch
        {
            <= 1.5 => Math.Max(1, (int)Math.Round((ram - 0.3) / 0.1)),
            <= 8 => (int)Math.Round((ram - 1.5) / 0.5) + 12,
            <= 16 => (int)Math.Round(ram - 8) + 25,
            _ => (int)Math.Round((ram - 16) / 2) + 33
        };
    }

    /// <summary>
    /// Upper bound of the manual slider, taken from PCL's <c>RefreshRam</c> (lines 123-130):
    /// the slider tops out slightly under the machine's total memory.
    /// </summary>
    public static int SliderMaxStep(double totalGb) => totalGb switch
    {
        <= 1.5 => (int)Math.Max(Math.Floor((totalGb - 0.3) / 0.1), 1),
        <= 8 => (int)Math.Floor((totalGb - 1.5) / 0.5) + 12,
        <= 16 => (int)Math.Floor(totalGb - 8) + 25,
        _ => (int)Math.Floor((totalGb - 16) / 2) + 33
    };

    // ---------------------------------------------------------------- GC selection

    /// <summary>
    /// PCL's ZGC-vs-G1GC decision (<c>ModLaunch.vb:1330-1335</c>).
    /// ZGC needs Java 15+, generational ZGC needs Java 21+, and ZGC also needs Windows 10 1809+.
    /// </summary>
    public static bool ShouldUseG1(GcMode mode, int javaMajor)
    {
        var useG1 = mode switch
        {
            GcMode.AutoZgc => javaMajor < 15,
            GcMode.ZgcOrG1 => javaMajor < 21,
            GcMode.G1Only or GcMode.TunedG1 => true,
            _ => true
        };

        // PCL forces G1GC on anything older than Windows 10 1809 because ZGC misbehaves there.
        if (!ZgcSupportedByOs()) useG1 = true;
        return useG1;
    }

    private static bool ZgcSupportedByOs()
    {
        if (!OperatingSystem.IsWindows()) return true;
        var version = Environment.OSVersion.Version;
        return version.Major >= 10 && version.Build >= 17763;
    }

    /// <summary>
    /// Builds the GC flags exactly as PCL does. Mirrors <c>ModLaunch.vb:1328-1367</c>:
    /// UnlockExperimentalVMOptions first, then the collector body, with the Java-version gates
    /// PCL applies (MaxPermSize on ≤7, ParallelRefProcEnabled on 8, heap-free ratios on ≥12,
    /// UseCompactObjectHeaders on ≥24, ZGenerational on 21/22).
    /// </summary>
    public static IReadOnlyList<string> BuildGcArguments(GcMode mode, int javaMajor, bool debug = false)
    {
        var args = new List<string>();
        // PCL: mode 3 means "player decides" — emit nothing at all.
        if (mode == GcMode.Manual) return args;

        var useG1 = ShouldUseG1(mode, javaMajor);
        args.Add("-XX:+UnlockExperimentalVMOptions");
        if (javaMajor >= 24) args.Add("-XX:+UseCompactObjectHeaders");

        if (useG1 && mode == GcMode.TunedG1)
        {
            // "优化的 G1GC" — PCL lines 1342-1353.
            args.Add("-XX:+UseG1GC");
            args.Add("-XX:G1NewSizePercent=20");
            args.Add("-XX:G1ReservePercent=20");
            args.Add("-XX:G1HeapRegionSize=32M");
            args.Add("-XX:MaxGCPauseMillis=50");
            if (!debug) args.Add("-XX:+PerfDisableSharedMem");
            if (javaMajor <= 7) args.Add("-XX:MaxPermSize=512m");
            if (javaMajor == 8) args.Add("-XX:+ParallelRefProcEnabled");
            if (javaMajor >= 12) args.Add("-XX:MinHeapFreeRatio=25"); // must exceed G1NewSizePercent
            if (javaMajor >= 12) args.Add("-XX:MaxHeapFreeRatio=40"); // must exceed MinHeapFreeRatio
        }
        else if (useG1)
        {
            // "Mojang G1GC" — PCL lines 1354-1361.
            args.Add("-XX:+UseG1GC");
            args.Add("-XX:G1NewSizePercent=20");
            args.Add("-XX:G1ReservePercent=20");
            args.Add("-XX:G1HeapRegionSize=32M");
            args.Add("-XX:MaxGCPauseMillis=50");
            if (javaMajor <= 7) args.Add("-XX:MaxPermSize=512m");
        }
        else
        {
            // ZGC — PCL lines 1362-1366. Java 23+ enables generational ZGC by default.
            args.Add("-XX:+UseZGC");
            if (javaMajor is 21 or 22) args.Add("-XX:+ZGenerational");
        }

        return args;
    }

    /// <summary>
    /// PCL strips any previous GC flag before adding its own (line 1337), using this pattern.
    /// Applying the preset twice therefore never duplicates or contradicts earlier flags.
    /// </summary>
    private static readonly Regex ManagedGcFlag = new(
        @"^( )*-XX:[+-]?(Use\w+GC|ZGenerational|UseCompactObjectHeaders|G1\w+Percent|G1\w+Size|(Max|Min)(GCPauseMillis|HeapFreeRatio))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ManagedPermFlag = new(
        @"^( )*-XX:(\+|-)?MaxPermSize",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ManagedHeapFlag = new(
        @"^( )*-Xm[sx]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>True when the advisor owns this argument (so it must be stripped before re-adding).</summary>
    public static bool IsManagedFlag(string arg) =>
        !string.IsNullOrEmpty(arg) &&
        (ManagedGcFlag.IsMatch(arg) || ManagedPermFlag.IsMatch(arg) || ManagedHeapFlag.IsMatch(arg));

    /// <summary>Removes previously applied optimization flags from a custom argument list.</summary>
    public static List<string> StripManagedFlags(IEnumerable<string> args) =>
        args.Where(a => !IsManagedFlag(a)).ToList();

    /// <summary>Backwards-compatible alias: the tuned G1GC preset for a modern JVM.</summary>
    public static IReadOnlyList<string> JvmOptimizationFlags => BuildGcArguments(GcMode.TunedG1, 21);

    /// <summary>
    /// The GC flags PCL would use for this machine + Java version. Never returns -Xms/-Xmx;
    /// heap sizing is handled separately so the two cannot fight each other.
    /// </summary>
    public static IReadOnlyList<string> GcFlagsFor(GcMode mode, int javaMajor, bool debug = false) =>
        BuildGcArguments(mode, javaMajor, debug);

    // ---------------------------------------------------------------- planning

    /// <summary>
    /// Builds a full plan with PCL's algorithm.
    /// <paramref name="modCount"/> and <paramref name="modable"/> drive the heap targets;
    /// <paramref name="javaMajor"/> drives the GC choice.
    /// </summary>
    public static MemoryPlan Recommend(
        int modCount = 0,
        bool modable = false,
        bool hasOptiFine = false,
        int javaMajor = 21,
        GcMode gcMode = GcMode.ZgcOrG1,
        bool debug = false)
    {
        var (totalMb, freeMb) = GetMachineMemory();
        var totalGb = totalMb / 1024.0;
        var freeGb = freeMb / 1024.0;

        var ramGb = GetRamAuto(freeGb, modCount, modable, hasOptiFine);
        var maxMb = (int)Math.Floor(ramGb * 1024);

        // PCL only sets -Xmx, so the "min" is informational: show what the game starts with.
        var minMb = Math.Min(maxMb, Math.Max(512, maxMb / 4));

        var gcFlags = BuildGcArguments(gcMode, javaMajor, debug);
        var collector = gcFlags.Any(a => a.Contains("UseZGC", StringComparison.Ordinal))
            ? "ZGC"
            : gcFlags.Any(a => a.Contains("UseG1GC", StringComparison.Ordinal)) ? "G1GC" : "自定义";

        var profile = modable
            ? $"可装 Mod 版本（{modCount} 个 Mod）"
            : hasOptiFine ? "OptiFine 版本" : "普通版本";

        var note = $"PCL 算法：可用内存 {freeGb:0.0} GB / 总内存 {totalGb:0.0} GB，" +
                   $"{profile} → {ramGb:0.0} GB，GC 策略 {collector}（Java {javaMajor}）";

        return new MemoryPlan(minMb, maxMb, totalMb, freeMb, note, modCount, javaMajor, gcFlags);
    }

    /// <summary>Convenience overload kept for callers that only know an instance folder.</summary>
    public static MemoryPlan RecommendForInstance(
        string? modsDirectory,
        string? loader,
        bool hasOptiFine = false,
        int javaMajor = 21,
        GcMode gcMode = GcMode.ZgcOrG1,
        bool debug = false)
    {
        // PCL: Fabric / Quilt / Forge / NeoForge / LiteLoader are all "modable".
        var modable = loader is { Length: > 0 } &&
                      !loader.Equals("vanilla", StringComparison.OrdinalIgnoreCase);
        var modCount = modable ? CountInstalledMods(modsDirectory) : 0;
        return Recommend(modCount, modable, hasOptiFine, javaMajor, gcMode, debug);
    }

    /// <summary>Applies a memory plan to instance launch settings (idempotent).</summary>
    public static void ApplyTo(InstanceLaunchSettings settings, MemoryPlan plan)
    {
        settings.MinMemoryMb = plan.MinMb;
        settings.MaxMemoryMb = plan.MaxMb;
        settings.OptimizeJvmArguments = true;
        settings.GcMode = plan.GcArguments is { Count: > 0 } ? settings.GcMode : GcMode.Manual;
    }
}
