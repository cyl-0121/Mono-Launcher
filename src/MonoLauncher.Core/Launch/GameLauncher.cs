using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MonoLauncher.Core.Auth;
using MonoLauncher.Core.Java;
using MonoLauncher.Core.Models;
using MonoLauncher.Core.Versions;

namespace MonoLauncher.Core.Launch;

public sealed class MissingFileException(IReadOnlyList<string> missing)
    : Exception($"启动所需文件缺失（{missing.Count} 个）：\n" + string.Join("\n", missing.Take(12)))
{
    public IReadOnlyList<string> Missing { get; } = missing;
}

public sealed class LaunchPlanResult
{
    public required LaunchPlan Plan { get; init; }
    public required IReadOnlyList<string> MissingFiles { get; init; }
    public bool Ready => MissingFiles.Count == 0;
}

public sealed class LaunchService
{
    private readonly AppPaths _paths;

    public LaunchService(AppPaths paths) => _paths = paths;

    /// <summary>Builds the classpath from the resolved version (honouring rules) plus the client jar.</summary>
    public string BuildClasspath(VersionInfo resolved)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in resolved.Libraries)
        {
            if (!VersionInstaller.IsAllowed(lib, new RuleContext())) continue;
            // Pure-native entries only carry classifiers and must not go on the classpath.
            if (lib.Downloads?.Artifact is null && lib.Natives is not null) continue;
            var p = _paths.LibraryPath(lib.Name);
            if (seen.Add(p)) entries.Add(p);
        }

        // Forge/NeoForge replace the vanilla jar with a patched client jar that modlauncher finds
        // through -DlibraryDirectory. Adding the vanilla jar as well makes both end up as modules
        // and Java fails with "Modules minecraft and _1._21._1 export package ...".
        var bootstrapped = resolved.MainClass?.Contains("BootstrapLauncher", StringComparison.OrdinalIgnoreCase) == true
                           || resolved.Libraries.Any(l =>
                               l.Name.Contains("neoforge", StringComparison.OrdinalIgnoreCase) &&
                               l.Name.Contains("client", StringComparison.OrdinalIgnoreCase));

        if (!bootstrapped)
        {
            var jarId = string.IsNullOrWhiteSpace(resolved.Jar) ? resolved.Id : resolved.Jar!;
            var jar = _paths.VersionJar(jarId);
            if (seen.Add(jar)) entries.Add(jar);
        }
        // For bootstrapped loaders the patched client jar lives under libraries and is discovered
        // by modlauncher via -DlibraryDirectory, so it must not be added to the classpath here.

        return string.Join(Path.PathSeparator, entries);
    }

    public LaunchPlanResult CreatePlan(
        VersionInfo resolved,
        MinecraftAccount account,
        JavaRuntime java,
        string gameDirectory,
        InstanceLaunchSettings settings)
    {
        Directory.CreateDirectory(gameDirectory);
        var classpath = BuildClasspath(resolved);
        var natives = Path.Combine(_paths.VersionDir(resolved.Id), "natives");
        var log4j = Path.Combine(_paths.VersionDir(resolved.Id), "log4j.xml");

        var options = new LaunchOptions
        {
            Version = resolved,
            Account = account,
            GameDirectory = gameDirectory,
            AssetsDirectory = _paths.AssetsDir,
            LibrariesDirectory = _paths.LibrariesDir,
            NativesDirectory = natives,
            Classpath = classpath,
            JavaPath = java.ExecutablePath,
            MinMemoryMb = settings.MinMemoryMb,
            MaxMemoryMb = settings.MaxMemoryMb,
            Width = settings.Width,
            Height = settings.Height,
            Fullscreen = settings.Fullscreen,
            DemoMode = settings.DemoMode,
            ServerAddress = settings.ServerAddress,
            ServerPort = settings.ServerPort,
            ExtraJvmArguments = MergeJvmArguments(settings),
            ExtraGameArguments = settings.ExtraGameArguments,
            Log4jConfigPath = File.Exists(log4j) ? log4j : null,
            VersionType = resolved.Type,
            LauncherName = "MonoLauncher",
            LauncherVersion = MonoLauncher.Core.AppVersion.Number
        };

        var missing = new List<string>();
        foreach (var entry in classpath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!File.Exists(entry)) missing.Add(entry);
        }
        if (!File.Exists(java.ExecutablePath)) missing.Add(java.ExecutablePath);
        if (resolved.AssetIndex is { } idx && !File.Exists(_paths.AssetIndexFile(idx.Id)))
            missing.Add(_paths.AssetIndexFile(idx.Id));

        return new LaunchPlanResult
        {
            Plan = LaunchArguments.Build(options),
            MissingFiles = missing
        };
    }

    /// <summary>
    /// Applies PCL's GC argument policy. PCL picks the collector from the actual Java major
    /// version and strips any previously managed flag first, so repeated applies never duplicate
    /// or leave a stale ZGC/G1GC pair behind.
    /// </summary>
    private static IReadOnlyList<string> MergeJvmArguments(InstanceLaunchSettings settings)
    {
        var custom = settings.ExtraJvmArguments ?? new List<string>();
        if (!settings.OptimizeJvmArguments)
            return custom;

        var javaMajor = settings.JavaMajorVersion > 0 ? settings.JavaMajorVersion : 21;
        var gcFlags = MemoryAdvisor.BuildGcArguments(settings.GcMode, javaMajor);
        if (gcFlags.Count == 0) return custom;

        var merged = new List<string>(gcFlags);
        merged.AddRange(custom.Where(a => !MemoryAdvisor.IsManagedFlag(a)));
        return merged;
    }
}

public sealed class InstanceLaunchSettings
{
    public int MinMemoryMb { get; set; } = 512;
    public int MaxMemoryMb { get; set; } = 4096;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public bool Fullscreen { get; set; }
    public bool DemoMode { get; set; }
    public string? ServerAddress { get; set; }
    public int? ServerPort { get; set; }
    public List<string> ExtraJvmArguments { get; set; } = new();
    public List<string> ExtraGameArguments { get; set; } = new();
    /// <summary>Apply PCL's GC argument policy (which collector is chosen depends on Java version).</summary>
    public bool OptimizeJvmArguments { get; set; }
    /// <summary>PCL "LaunchAdvanceGC" equivalent; decides ZGC vs G1GC.</summary>
    public GcMode GcMode { get; set; } = GcMode.ZgcOrG1;
    /// <summary>Java major version of the runtime actually used, so PCL's version gates apply.</summary>
    public int JavaMajorVersion { get; set; }
}

public enum GameLogLevel { Trace, Info, Warn, Error }

/// <summary>One line of game output, tagged with the process lifetime timestamp and a guessed level。</summary>
public sealed record GameLogLine(long Sequence, DateTimeOffset Time, GameLogLevel Level, string Text)
{
    /// <summary>
    /// Minecraft writes "[12:34:56] [main/WARN]: ..." on 1.7+, and "[12:34:56 WARN]: ..." on older
    /// versions; Forge/NeoForge add their own prefixes. Scanning for the level keyword is enough
    /// to colour the live console without parsing every log format.
    /// </summary>
    public static GameLogLevel DetectLevel(string text)
    {
        if (string.IsNullOrEmpty(text)) return GameLogLevel.Info;

        // Exception traces are what people actually scroll for; treat them as errors.
        if (text.StartsWith("Exception ", StringComparison.Ordinal) ||
            text.StartsWith("\tat ", StringComparison.Ordinal) ||
            text.StartsWith("Caused by:", StringComparison.Ordinal) ||
            text.Contains("FATAL", StringComparison.Ordinal))
            return GameLogLevel.Error;

        if (text.Contains("/ERROR]", StringComparison.Ordinal) ||
            text.Contains(" ERROR]", StringComparison.Ordinal) ||
            text.Contains("[ERROR]", StringComparison.Ordinal) ||
            text.Contains("/SEVERE]", StringComparison.Ordinal))
            return GameLogLevel.Error;

        if (text.Contains("/WARN]", StringComparison.Ordinal) ||
            text.Contains(" WARN]", StringComparison.Ordinal) ||
            text.Contains("[WARN]", StringComparison.Ordinal))
            return GameLogLevel.Warn;

        if (text.Contains("/DEBUG]", StringComparison.Ordinal) ||
            text.Contains("/TRACE]", StringComparison.Ordinal))
            return GameLogLevel.Trace;

        return GameLogLevel.Info;
    }
}

public sealed class GameSession : IDisposable
{
    private const int MaxBufferedLines = 5000;

    private readonly Process _process;
    private readonly StreamWriter? _log;
    private readonly LinkedList<GameLogLine> _lines = new();
    private readonly object _lock = new();
    private long _sequence;
    private bool _disposed;

    public int ProcessId => _process.Id;
    public string LogPath { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    /// <summary>Shown in the live-log window title ("1.21.1 · Fabric").</summary>
    public string InstanceName { get; set; } = "";
    public string VersionId { get; set; } = "";

    /// <summary>Raised on the process's output thread. Handlers must marshal to the UI thread.</summary>
    public event Action<string>? OutputReceived;
    /// <summary>Same data plus the sequence number, timestamp and guessed level.</summary>
    public event Action<GameLogLine>? LineAppended;

    internal GameSession(Process process, string logPath, StreamWriter? log)
    {
        _process = process;
        LogPath = logPath;
        _log = log;
    }

    /// <summary>Snapshot of the buffered tail, oldest first. Safe to call from any thread.</summary>
    public IReadOnlyList<GameLogLine> Snapshot()
    {
        lock (_lock) return _lines.ToArray();
    }

    /// <summary>Plain text tail (used by the CLI and by the AI tools).</summary>
    public string RecentOutput
    {
        get
        {
            var lines = Snapshot();
            var sb = new StringBuilder();
            foreach (var line in lines) sb.AppendLine(line.Text);
            return sb.ToString();
        }
    }

    public int BufferedLineCount
    {
        get { lock (_lock) return _lines.Count; }
    }

    public bool HasExited
    {
        get { try { return _process.HasExited; } catch { return true; } }
    }

    public int? ExitCode
    {
        get { try { return _process.HasExited ? _process.ExitCode : null; } catch { return null; } }
    }

    internal void AppendLine(string line)
    {
        if (line is null) return;
        GameLogLine entry;
        lock (_lock)
        {
            entry = new GameLogLine(++_sequence, DateTimeOffset.Now, GameLogLine.DetectLevel(line), line);
            _lines.AddLast(entry);
            // Bounded ring: the live window only needs a scrollback, not the whole session.
            while (_lines.Count > MaxBufferedLines) _lines.RemoveFirst();
        }
        try { _log?.WriteLine(line); } catch { }

        OutputReceived?.Invoke(line);
        LineAppended?.Invoke(entry);
    }

    public Task<int> WaitForExitAsync(CancellationToken ct = default) =>
        _process.WaitForExitAsync(ct).ContinueWith(_ => _process.ExitCode, TaskScheduler.Default);

    public void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _log?.Flush(); _log?.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
    }
}

public sealed class GameLauncher
{
    private readonly AppPaths _paths;

    public GameLauncher(AppPaths paths) => _paths = paths;

    public GameSession Launch(LaunchPlan plan)
    {
        if (!File.Exists(plan.JavaPath))
            throw new FileNotFoundException("Java 可执行文件不存在", plan.JavaPath);

        Directory.CreateDirectory(plan.WorkingDirectory);
        Directory.CreateDirectory(_paths.LogsDir);
        var logPath = Path.Combine(_paths.LogsDir,
            $"game-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };

        var psi = new ProcessStartInfo(plan.JavaPath)
        {
            WorkingDirectory = plan.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in plan.Arguments)
            psi.ArgumentList.Add(arg);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var session = new GameSession(process, logPath, log);
        // Ctrl+C / kill on the JVM ends the stdout stream abruptly; SurfaceError keeps the UI
        // from throwing inside the async read loop (which used to crash the process).
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) SafeAppend(session, e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) SafeAppend(session, e.Data); };

        log.WriteLine($"# MonoLauncher launch {DateTimeOffset.Now:O}");
        log.WriteLine($"# java: {plan.JavaPath}");
        log.WriteLine($"# workdir: {plan.WorkingDirectory}");
        log.WriteLine($"# command: {LaunchArguments.RedactCommandLine(plan.CommandLinePreview)}");
        log.WriteLine();

        if (!process.Start())
            throw new InvalidOperationException("无法启动 Java 进程");

        session.AppendLine($"[MonoLauncher] 已启动 Minecraft (pid {process.Id})");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return session;
    }

    /// <summary>
    /// A subscriber that throws must not tear down the stdout read loop, so exceptions from
    /// AppendLine are swallowed here instead of escaping into Process's async callback.
    /// </summary>
    private static void SafeAppend(GameSession session, string line)
    {
        try { session.AppendLine(line); }
        catch { /* the console window closing must never kill the launcher */ }
    }

    /// <summary>Finds the newest crash report produced after the session started.</summary>
    public static string? FindCrashReport(string gameDirectory, DateTimeOffset since)
    {
        var dir = Path.Combine(gameDirectory, "crash-reports");
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, "*.txt")
            .Select(f => new FileInfo(f))
            .Where(f => f.LastWriteTimeUtc >= since.UtcDateTime.AddSeconds(-5))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => f.FullName)
            .FirstOrDefault();
    }

    public static string SummariseCrash(string reportPath, int maxLines = 40)
    {
        try
        {
            var lines = File.ReadLines(reportPath).Take(maxLines * 3).ToList();
            var sb = new StringBuilder();
            var descriptionSeen = false;
            foreach (var line in lines)
            {
                sb.AppendLine(line);
                if (line.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
                    descriptionSeen = true;
                if (descriptionSeen && sb.ToString().Split('\n').Length > maxLines) break;
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"无法读取崩溃报告: {ex.Message}";
        }
    }
}
