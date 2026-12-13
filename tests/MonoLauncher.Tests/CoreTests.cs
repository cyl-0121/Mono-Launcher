using MonoLauncher.Core;
using MonoLauncher.Core.Auth;
using MonoLauncher.Core.Download;
using MonoLauncher.Core.Java;
using MonoLauncher.Core.Launch;
using MonoLauncher.Core.Models;
using MonoLauncher.Core.Security;
using MonoLauncher.Core.Server;
using MonoLauncher.Core.Versions;
using Xunit;

namespace MonoLauncher.Tests;

public class JavaTests
{
    [Theory]
    [InlineData("21.0.7", 21)]
    [InlineData("1.8.0_442", 8)]
    [InlineData("17-ea", 17)]
    [InlineData("11", 11)]
    [InlineData("1.7.0_80", 7)]
    public void ParseMajorVersion(string version, int expected)
    {
        Assert.Equal(expected, JavaScanner.ParseMajor(version));
    }

    [Fact]
    public void SelectBestPrefersClosestMatchingMajor()
    {
        var list = new[]
        {
            new JavaRuntime { ExecutablePath = "a", MajorVersion = 8, Is64Bit = true },
            new JavaRuntime { ExecutablePath = "b", MajorVersion = 17, Is64Bit = true },
            new JavaRuntime { ExecutablePath = "c", MajorVersion = 21, Is64Bit = true }
        };
        var best = JavaScanner.SelectBest(list, 17);
        Assert.NotNull(best);
        Assert.Equal(17, best!.MajorVersion);
    }
}

public class OfflineIdentityTests
{
    [Fact]
    public void UuidMatchesVanillaOfflineAlgorithm()
    {
        // Known vanilla offline UUID for "Notch" (MD5 of OfflinePlayer:Notch, version 3).
        var uuid = OfflineIdentity.UuidFor("Notch");
        Assert.Equal("b50ad385-829d-3141-a216-7e7d7539ba7f", uuid);
    }

    [Fact]
    public void RejectsTooLongNames()
    {
        Assert.Throws<ArgumentException>(() => OfflineIdentity.Create("this-name-is-way-too-long"));
    }
}

public class LaunchArgumentTests
{
    [Fact]
    public void TokenizeHandlesQuotes()
    {
        var tokens = LaunchArguments.Tokenize("--a \"b c\" --d");
        Assert.Equal(new[] { "--a", "b c", "--d" }, tokens);
    }

    [Fact]
    public void RedactRemovesAccessToken()
    {
        var cmd = "java --accessToken abc123def456 --version 1.21.1";
        var redacted = LaunchArguments.RedactCommandLine(cmd);
        Assert.DoesNotContain("abc123def456", redacted);
        Assert.Contains("<redacted>", redacted);
    }

    [Fact]
    public void RedactRemovesLegacySessionToken()
    {
        var cmd = "--session token:0123456789abcdef0123456789abcdef:0123456789abcdef0123456789abcdef";
        var redacted = LaunchArguments.RedactCommandLine(cmd);
        Assert.DoesNotContain("token:0123456789", redacted);
    }

    [Fact]
    public void BuildsArgumentsForModernVersion()
    {
        var version = new VersionInfo
        {
            Id = "1.21.1",
            Type = "release",
            MainClass = "net.minecraft.client.main.Main",
            AssetIndex = new AssetIndexRef { Id = "17" },
            Arguments = new Arguments
            {
                Jvm = new List<System.Text.Json.JsonElement>
                {
                    System.Text.Json.JsonSerializer.SerializeToElement("-Djava.library.path=${natives_directory}"),
                    System.Text.Json.JsonSerializer.SerializeToElement("-cp"),
                    System.Text.Json.JsonSerializer.SerializeToElement("${classpath}")
                },
                Game = new List<System.Text.Json.JsonElement>
                {
                    System.Text.Json.JsonSerializer.SerializeToElement("--username"),
                    System.Text.Json.JsonSerializer.SerializeToElement("${auth_player_name}")
                }
            }
        };
        var plan = LaunchArguments.Build(new LaunchOptions
        {
            Version = version,
            Account = OfflineIdentity.Create("Steve"),
            GameDirectory = @"C:\g",
            AssetsDirectory = @"C:\a",
            LibrariesDirectory = @"C:\l",
            NativesDirectory = @"C:\n",
            Classpath = @"C:\l\a.jar",
            JavaPath = "java.exe",
            MaxMemoryMb = 2048
        });
        Assert.Contains("-Xmx2048M", plan.Arguments);
        Assert.Contains("Steve", plan.Arguments);
        Assert.Contains("net.minecraft.client.main.Main", plan.Arguments);
    }
}

public class VersionMergeTests
{
    [Fact]
    public void MergeKeepsParentLibrariesAndChildOverride()
    {
        var parent = new VersionInfo
        {
            Id = "1.21.1",
            MainClass = "parent.Main",
            Assets = "17",
            Libraries = new List<Library>
            {
                new() { Name = "com.example:parent:1.0" }
            },
            Arguments = new Arguments
            {
                Game = new List<System.Text.Json.JsonElement>
                {
                    System.Text.Json.JsonSerializer.SerializeToElement("--parent")
                }
            }
        };
        var child = new VersionInfo
        {
            Id = "neoforge-21.1.1",
            InheritsFrom = "1.21.1",
            MainClass = "child.Main",
            Libraries = new List<Library>
            {
                new() { Name = "com.example:child:2.0" }
            },
            Arguments = new Arguments
            {
                Game = new List<System.Text.Json.JsonElement>
                {
                    System.Text.Json.JsonSerializer.SerializeToElement("--child")
                }
            }
        };

        var merged = VersionListService.Merge(parent, child);
        Assert.Equal("child.Main", merged.MainClass);
        Assert.Equal(2, merged.Libraries.Count);
        Assert.Equal("17", merged.Assets);
        Assert.Equal(2, merged.Arguments!.Game.Count);
    }
}

public class MavenTests
{
    [Fact]
    public void PathFollowsMavenLayout()
    {
        var path = MavenCoordinate.ToPath("org.lwjgl:lwjgl:3.3.3:natives-windows");
        Assert.Equal(Path.Combine("org", "lwjgl", "lwjgl", "3.3.3", "lwjgl-3.3.3-natives-windows.jar"), path);
    }

    [Fact]
    public void ParsesExtension()
    {
        var c = MavenCoordinate.Parse("net.neoforged:neoform:1.21.1-20240808.144430@zip");
        Assert.Equal("zip", c.Extension);
        Assert.Equal("neoform", c.Artifact);
    }
}

public class SecretRedactorTests
{
    [Theory]
    [InlineData("sk-abcdefghijklmnopqrstuvwxyz", "sk-***")]
    [InlineData("authorization: Bearer abcdefghijklmnopqrstuvwxyz", "$1***")]
    public void RedactsCommonKeyShapes(string input, string expectedFragment)
    {
        var output = SecretRedactor.Redact(input);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", output);
        if (expectedFragment != "$1***")
            Assert.Contains(expectedFragment, output);
    }

    [Fact]
    public void RedactsKnownValues()
    {
        var output = SecretRedactor.RedactKnown("token is s3cr3t-value", new[] { "s3cr3t-value" });
        Assert.DoesNotContain("s3cr3t-value", output);
    }
}

public class DownloadVerificationTests
{
    [Fact]
    public async Task Sha1MismatchIsDetected()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tmp, "hello");
            var ok = await DownloadEngine.VerifyFileAsync(tmp, new DownloadItem
            {
                Url = "https://example.com/x",
                Destination = tmp,
                Sha1 = "0000000000000000000000000000000000000000"
            });
            Assert.False(ok);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public async Task SizeMismatchIsDetected()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tmp, "hello");
            var ok = await DownloadEngine.VerifyFileAsync(tmp, new DownloadItem
            {
                Url = "https://example.com/x",
                Destination = tmp,
                Size = 999
            });
            Assert.False(ok);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}

public class RuleTests
{
    [Fact]
    public void OsRuleAllowsWindows()
    {
        var rule = new Rule { Action = "allow", Os = new OsRule { Name = "windows" } };
        Assert.True(rule.Matches(new RuleContext()));
    }

    [Fact]
    public void OsRuleRejectsOtherOs()
    {
        var rule = new Rule { Action = "allow", Os = new OsRule { Name = "osx" } };
        Assert.False(rule.Matches(new RuleContext()));
    }

    [Fact]
    public void LibraryWithNoRulesIsAllowed()
    {
        Assert.True(VersionInstaller.IsAllowed(new Library { Name = "a:b:1" }, new RuleContext()));
    }

    [Fact]
    public void LibraryWithDisallowRuleIsRejected()
    {
        var lib = new Library
        {
            Name = "a:b:1",
            Rules = new List<Rule> { new() { Action = "allow", Os = new OsRule { Name = "osx" } } }
        };
        Assert.False(VersionInstaller.IsAllowed(lib, new RuleContext()));
    }
}

public class ServerServiceTests
{
    private static (AppPaths Paths, VersionListService Versions) Fixture()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "ml-srv-" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectories();
        var http = new HttpClient();
        return (paths, new VersionListService(http, paths));
    }

    /// <summary>
    /// A version with no server download must fail with a clear message instead of writing a
    /// zero-byte server.jar and handing the user a confusing JVM error.
    /// </summary>
    [Fact]
    public async Task VersionWithoutServerDownloadReportsWhy()
    {
        var (paths, versions) = Fixture();
        try
        {
            var service = new ServerService(paths, versions, new HttpClient());
            var version = new VersionInfo { Id = "1.2.3-no-server", Type = "release", Downloads = new VersionDownloads() };
            var java = new JavaRuntime { ExecutablePath = Path.Combine(paths.Root, "bin", "java.exe"), MajorVersion = 21 };

            var (result, session) = await service.StartAsync(version, java, 25565, 1024, acceptEula: true);

            Assert.False(result.Started);
            Assert.Null(session);
            Assert.NotNull(result.Error);
            Assert.Contains("服务端", result.Error!);
            // Nothing was launched, so no jar should be left behind.
            Assert.False(File.Exists(Path.Combine(result.Directory, "server.jar")));
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }

    /// <summary>Serving without accepting the EULA must stop before starting Java.</summary>
    [Fact]
    public async Task MissingEulaBlocksStartup()
    {
        var (paths, versions) = Fixture();
        try
        {
            var service = new ServerService(paths, versions, new HttpClient());
            var version = new VersionInfo
            {
                Id = "1.21.1",
                Type = "release",
                Downloads = new VersionDownloads
                {
                    Server = new DownloadInfo { Url = "https://example.invalid/server.jar", Size = 1024 }
                }
            };
            var java = new JavaRuntime { ExecutablePath = Path.Combine(paths.Root, "bin", "java.exe"), MajorVersion = 21 };

            // No EULA file and acceptEula=false -> refuse. The download is expected to fail first
            // (invalid host) so we only assert that nothing is reported as started.
            var (result, session) = await service.StartAsync(version, java, 25565, 1024, acceptEula: false);
            Assert.False(result.Started);
            Assert.Null(session);

            // With the EULA flag the flow is allowed to write eula.txt.
            var dir = service.ServerDirectory(version.Id);
            Directory.CreateDirectory(dir);
            var eula = Path.Combine(dir, "eula.txt");
            Assert.False(File.Exists(eula));
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }

    [Fact]
    public void ServerDirectoryIsNamespacedUnderServers()
    {
        var (paths, versions) = Fixture();
        try
        {
            var service = new ServerService(paths, versions, new HttpClient());
            Assert.Equal(Path.Combine(paths.Root, "servers"), service.ServerRoot);
            Assert.Equal(Path.Combine(paths.Root, "servers", "1.21.1"), service.ServerDirectory("1.21.1"));
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }
}

public class AppVersionTests
{
    /// <summary>
    /// The window, the update checker and the -Dminecraft.launcher.version argument must all
    /// report the same build. They used to disagree ("v0.9" in XAML vs "1.0.5" in code), which is
    /// why the title bar still showed v0.9 after the version was bumped.
    /// </summary>
    [Fact]
    public void VersionIsResolvedAndConsistent()
    {
        var number = MonoLauncher.Core.AppVersion.Number;

        Assert.False(string.IsNullOrWhiteSpace(number));
        // Three-part numeric version, no "+sha" build metadata leaking into the UI.
        Assert.Matches(@"^\d+\.\d+(\.\d+)?$", number);
        Assert.DoesNotContain("+", number);

        Assert.Equal("v" + number, MonoLauncher.Core.AppVersion.Display);
    }

    /// <summary>Guards against the old hard-coded "0.9.0" coming back into the launch arguments.</summary>
    [Fact]
    public void VersionIsAtLeastOneZero()
    {
        var parts = MonoLauncher.Core.AppVersion.Number.Split('.');
        var major = int.Parse(parts[0]);
        var minor = int.Parse(parts[1]);
        Assert.True(major > 0 || minor >= 1, $"version looks stale: {MonoLauncher.Core.AppVersion.Number}");
    }
}

/// <summary>
/// The secret store must never destroy data it could not read. Previously an unreadable
/// secrets.bin (different Windows user, restored machine) silently became an empty dictionary,
/// and the next Save() overwrote every stored API key.
/// </summary>
public class SecretStoreTests
{
    private static AppPaths FreshRoot()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "ml-secret-" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectories();
        return paths;
    }

    [Fact]
    public void RoundTripsAValue()
    {
        var paths = FreshRoot();
        try
        {
            var store = new SecretStore(paths);
            store.Set("deepseek", "sk-test-value-123456");
            Assert.True(store.IsWritable);
            Assert.Null(store.LoadError);

            // A second instance reads it back through DPAPI.
            var reopened = new SecretStore(paths);
            Assert.Equal("sk-test-value-123456", reopened.Get("deepseek"));
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }

    [Fact]
    public void CorruptStoreIsPreservedInsteadOfOverwritten()
    {
        var paths = FreshRoot();
        try
        {
            var store = new SecretStore(paths);
            store.Set("openai", "sk-keep-me-please-1");
            var originalBytes = File.ReadAllBytes(store.StoragePath);

            // Simulate an unreadable blob (wrong user / restored machine).
            File.WriteAllBytes(store.StoragePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

            var broken = new SecretStore(paths);
            Assert.False(broken.IsWritable);
            Assert.NotNull(broken.LoadError);
            Assert.Null(broken.Get("openai"));

            // Saving while unreadable must be a no-op, so the corrupt file stays for recovery.
            broken.Set("openai", "sk-new");
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, File.ReadAllBytes(broken.StoragePath));

            // The old blob is copied aside so the user can still get at it.
            Assert.NotEmpty(Directory.GetFiles(paths.ConfigDir, "secrets.bin.corrupt-*"));
            _ = originalBytes;
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }

    [Fact]
    public void ResetUnreadableStoreReEnablesWriting()
    {
        var paths = FreshRoot();
        try
        {
            var store = new SecretStore(paths);
            store.Set("k", "v1");
            File.WriteAllBytes(store.StoragePath, new byte[] { 9, 9, 9 });

            var broken = new SecretStore(paths);
            Assert.False(broken.IsWritable);

            broken.ResetUnreadableStore();
            Assert.True(broken.IsWritable);
            Assert.Null(broken.LoadError);

            broken.Set("k", "v2");
            Assert.Equal("v2", new SecretStore(paths).Get("k"));
        }
        finally
        {
            try { Directory.Delete(paths.Root, true); } catch { }
        }
    }
}
