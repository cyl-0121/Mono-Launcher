using System.Diagnostics;
using System.Text;
using MonoLauncher.Core.Java;
using MonoLauncher.Core.Models;
using MonoLauncher.Core.Versions;

namespace MonoLauncher.Core.Server;

public sealed class ServerLaunchResult
{
    public required string Directory { get; init; }
    public required string JavaPath { get; init; }
    public required int Port { get; init; }
    public required bool Started { get; init; }
    public required IReadOnlyList<string> Steps { get; init; }
    public string? Error { get; init; }
    /// <summary>eula.txt had to be accepted for the server to boot.</summary>
    public bool EulaAccepted { get; init; }
}

public sealed class ServerSession : IDisposable
{
    private readonly Process _process;
    private readonly LinkedList<string> _lines = new();
    private readonly object _lock = new();

    public int ProcessId => _process.Id;
    public string Directory { get; }
    public int Port { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

    public event Action<string>? OutputReceived;

    internal ServerSession(Process process, string directory, int port)
    {
        _process = process;
        Directory = directory;
        Port = port;
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_lock) return _lines.ToArray();
    }

    public string RecentOutput
    {
        get
        {
            var lines = Snapshot();
            var sb = new StringBuilder();
            foreach (var line in lines) sb.AppendLine(line);
            return sb.ToString();
        }
    }

    public bool HasExited
    {
        get { try { return _process.HasExited; } catch { return true; } }
    }

    internal void AppendLine(string line)
    {
        lock (_lock)
        {
            _lines.AddLast(line);
            while (_lines.Count > 4000) _lines.RemoveFirst();
        }
        // Do NOT write back to stdin here: echoing server output into its own console
        // would inject log lines as commands.
        OutputReceived?.Invoke(line);
    }

    /// <summary>Sends a command to the server console (e.g. "stop", "op Steve").</summary>
    public void SendCommand(string command)
    {
        try
        {
            _process.StandardInput.WriteLine(command);
            _process.StandardInput.Flush();
        }
        catch { }
    }

    public Task<int> WaitForExitAsync(CancellationToken ct = default) =>
        _process.WaitForExitAsync(ct).ContinueWith(_ => _process.ExitCode, TaskScheduler.Default);

    public void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        try { _process.StandardInput.Close(); } catch { }
        try { _process.Dispose(); } catch { }
    }
}

/// <summary>
/// One-click Minecraft server: downloads the vanilla server jar for the chosen version if needed,
/// writes a minimal server.properties, accepts the EULA when the user asked for it, and starts the
/// JVM with sane memory flags.
/// </summary>
public sealed class ServerService
{
    private readonly AppPaths _paths;
    private readonly VersionListService _versions;
    private readonly HttpClient _http;

    public ServerService(AppPaths paths, VersionListService versions, HttpClient http)
    {
        _paths = paths;
        _versions = versions;
        _http = http;
    }

    public string ServerRoot => Path.Combine(_paths.Root, "servers");
    public string ServerDirectory(string id) => Path.Combine(ServerRoot, id);

    /// <summary>
    /// Prepares and starts a server for <paramref name="version"/>. Progress messages describe each
    /// step so the UI can show what is happening during the (sometimes slow) jar download.
    /// </summary>
    public async Task<(ServerLaunchResult Result, ServerSession? Session)> StartAsync(
        VersionInfo version,
        JavaRuntime java,
        int port,
        int maxMemoryMb,
        bool acceptEula,
        string? motd = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var steps = new List<string>();
        var dir = ServerDirectory(version.Id);
        Directory.CreateDirectory(dir);

        // 1) server jar
        var jar = Path.Combine(dir, "server.jar");
        var serverDownload = version.Downloads?.Server;
        if (!File.Exists(jar) || new FileInfo(jar).Length == 0)
        {
            if (serverDownload is null || string.IsNullOrWhiteSpace(serverDownload.Url))
            {
                return (new ServerLaunchResult
                {
                    Directory = dir, JavaPath = java.ExecutablePath, Port = port, Started = false,
                    Steps = steps,
                    Error = $"版本 {version.Id} 没有提供官方服务端下载（{version.Type} 可能不支持开服）"
                }, null);
            }

            progress?.Report($"下载服务端 server.jar（{serverDownload.Size / 1024 / 1024.0:0.0} MB）…");
            steps.Add($"下载 server.jar {serverDownload.Size / 1024 / 1024.0:0.0} MB");
            try
            {
                using var response = await _http.GetAsync(serverDownload.Url, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var tmp = jar + ".part";
                await using (var target = File.Create(tmp))
                {
                    await response.Content.CopyToAsync(target, ct).ConfigureAwait(false);
                }
                File.Move(tmp, jar, overwrite: true);
            }
            catch (Exception ex)
            {
                return Fail(dir, java, port, steps, "下载服务端失败：" + ex.Message);
            }
        }
        else
        {
            steps.Add("复用已有的 server.jar");
        }

        // 2) server.properties (only when missing, never overwrite a tuned file)
        var props = Path.Combine(dir, "server.properties");
        if (!File.Exists(props))
        {
            progress?.Report("写入 server.properties…");
            var text = new StringBuilder()
                .AppendLine($"server-port={port}")
                .AppendLine($"motd={motd ?? "MonoLauncher 服务器"}")
                .AppendLine("max-players=10")
                .AppendLine("online-mode=false")
                .AppendLine("view-distance=10")
                .AppendLine("spawn-protection=0")
                .AppendLine("enable-command-block=true")
                .ToString();
            await File.WriteAllTextAsync(props, text, ct).ConfigureAwait(false);
            steps.Add($"写入 server.properties（端口 {port}，offline 模式）");
        }
        else
        {
            steps.Add("保留已有的 server.properties");
        }

        // 3) EULA — Mojang requires an explicit agreement; we never fake one silently.
        var eula = Path.Combine(dir, "eula.txt");
        var eulaAccepted = false;
        if (acceptEula)
        {
            await File.WriteAllTextAsync(eula,
                "# 由 MonoLauncher 一键开服写入；表示已同意 https://aka.ms/MinecraftEULA\n" +
                "eula=true\n", ct).ConfigureAwait(false);
            eulaAccepted = true;
            steps.Add("已同意 EULA（eula.txt）");
        }
        else if (!File.Exists(eula))
        {
            return Fail(dir, java, port, steps,
                "启动服务端需要先同意 Minecraft 最终用户许可协议（EULA）。请勾选「同意 EULA」后重试。");
        }

        // 4) start the JVM
        progress?.Report("启动服务端…");
        var psi = new ProcessStartInfo(java.ExecutablePath)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add($"-Xms{Math.Max(512, maxMemoryMb / 2)}M");
        psi.ArgumentList.Add($"-Xmx{maxMemoryMb}M");
        psi.ArgumentList.Add("-jar");
        psi.ArgumentList.Add("server.jar");
        psi.ArgumentList.Add("nogui");

        Process process;
        try
        {
            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start())
                return Fail(dir, java, port, steps, "无法启动 Java 进程");
        }
        catch (Exception ex)
        {
            return Fail(dir, java, port, steps, "启动服务端进程失败：" + ex.Message);
        }

        var session = new ServerSession(process, dir, port);
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) SafeAppend(session, e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) SafeAppend(session, e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        steps.Add($"已启动服务端（pid {process.Id}，端口 {port}）");
        progress?.Report("服务端已启动");
        return (new ServerLaunchResult
        {
            Directory = dir,
            JavaPath = java.ExecutablePath,
            Port = port,
            Started = true,
            Steps = steps,
            EulaAccepted = eulaAccepted
        }, session);
    }

    private static void SafeAppend(ServerSession session, string line)
    {
        try { session.AppendLine(line); } catch { }
    }

    private static (ServerLaunchResult, ServerSession?) Fail(
        string dir, JavaRuntime java, int port, List<string> steps, string error) =>
        (new ServerLaunchResult
        {
            Directory = dir, JavaPath = java.ExecutablePath, Port = port,
            Started = false, Steps = steps.ToList(), Error = error
        }, null);
}
