using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MonoLauncher.App.Services;
using MonoLauncher.Core.Launch;

namespace MonoLauncher.App.ViewModels;

/// <summary>One rendered line in the live console (sequence number makes de-dup trivial).</summary>
public sealed partial class LiveLogRow : ObservableObject
{
    public required long Sequence { get; init; }
    public required string Time { get; init; }
    public required string Level { get; init; }
    public required string Text { get; init; }
    public required GameLogLevel Kind { get; init; }

    public string Brush => Kind switch
    {
        GameLogLevel.Error => "#FF6B6B",
        GameLogLevel.Warn => "#E0A030",
        GameLogLevel.Trace => "#6A6A6A",
        _ => "#C9C9C9"
    };
}

/// <summary>
/// Backing model for the standalone live-log window ("显示 MC 的实时日志").
/// Lines arrive on the game process's stdout thread; they are queued and flushed to the
/// observable collection on the UI thread in batches so a chatty mod cannot freeze the window.
/// </summary>
public sealed partial class LiveLogViewModel : ObservableObject, IDisposable
{
    private const int MaxRows = 4000;
    private readonly List<GameLogLine> _pending = new();
    private readonly object _gate = new();
    private readonly DispatcherTimer _flush;
    private bool _disposed;

    public ObservableCollection<GameSession> Sessions { get; } = new();
    public ObservableCollection<LiveLogRow> Rows { get; } = new();

    [ObservableProperty] private GameSession? _selectedSession;
    [ObservableProperty] private string _levelFilter = "全部";
    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _searchText = "";

    public ObservableCollection<string> LevelFilters { get; } = new() { "全部", "信息+", "仅警告", "仅错误" };

    /// <summary>Raised when the view should scroll the newest row into view.</summary>
    public event Action? ScrollRequested;

    public LiveLogViewModel(GameSession? initial = null)
    {
        ReloadSessions();
        if (initial is not null) SelectedSession = initial;
        GameSessionRegistry.Changed += OnRegistryChanged;
        GameSessionRegistry.LineAppended += OnLine;

        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _flush.Tick += (_, _) => Flush();
        _flush.Start();
    }

    private void OnRegistryChanged() =>
        Dispatcher.UIThread.Post(() =>
        {
            ReloadSessions();
            UpdateStatus();
        });

    private void OnLine(GameSession session, GameLogLine line)
    {
        if (IsPaused) return;
        if (!ReferenceEquals(session, SelectedSession)) return;
        lock (_gate)
        {
            _pending.Add(line);
            // A mod spamming thousands of lines per second must not grow this list without bound.
            if (_pending.Count > MaxRows) _pending.RemoveRange(0, _pending.Count - MaxRows);
        }
    }

    private void Flush()
    {
        List<GameLogLine> batch;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            batch = new List<GameLogLine>(_pending);
            _pending.Clear();
        }

        var appended = false;
        foreach (var line in batch)
        {
            // Attach to the running game: a new session while the window is open should follow it.
            if (SelectedSession is null || line.Sequence > 0)
            {
                var row = Convert(line);
                if (row is null) continue;
                Rows.Add(row);
                appended = true;
            }
        }
        if (!appended) return;

        while (Rows.Count > MaxRows) Rows.RemoveAt(0);
        if (AutoScroll && !IsPaused) ScrollRequested?.Invoke();
        UpdateStatus();
    }

    private LiveLogRow? Convert(GameLogLine line)
    {
        if (!MatchesLevel(line.Level)) return null;
        if (!string.IsNullOrWhiteSpace(SearchText) &&
            !line.Text.Contains(SearchText, StringComparison.OrdinalIgnoreCase))
            return null;
        return new LiveLogRow
        {
            Sequence = line.Sequence,
            Time = line.Time.ToString("HH:mm:ss"),
            Level = line.Level switch
            {
                GameLogLevel.Error => "ERROR",
                GameLogLevel.Warn => "WARN",
                GameLogLevel.Trace => "TRACE",
                _ => "INFO"
            },
            Text = line.Text,
            Kind = line.Level
        };
    }

    private bool MatchesLevel(GameLogLevel level) => LevelFilter switch
    {
        "信息+" => true,
        "仅警告" => level == GameLogLevel.Warn,
        "仅错误" => level == GameLogLevel.Error,
        _ => true
    };

    public void ReloadSessions()
    {
        var current = SelectedSession?.ProcessId;
        Sessions.Clear();
        foreach (var session in GameSessionRegistry.Snapshot().OrderByDescending(s => s.StartedAt))
            Sessions.Add(session);
        SelectedSession = Sessions.FirstOrDefault(s => s.ProcessId == current) ?? Sessions.FirstOrDefault();
        UpdateStatus();
    }

    /// <summary>Rebuilds the visible rows from the session's buffered tail (filter/search changed).</summary>
    public void Rebuild()
    {
        Rows.Clear();
        lock (_gate) _pending.Clear();
        if (SelectedSession is null) return;
        foreach (var line in SelectedSession.Snapshot())
        {
            var row = Convert(line);
            if (row is not null) Rows.Add(row);
        }
        while (Rows.Count > MaxRows) Rows.RemoveAt(0);
        if (AutoScroll) ScrollRequested?.Invoke();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (SelectedSession is null)
        {
            StatusText = GameSessionRegistry.Any ? "选择一个运行中的游戏" : "当前没有运行中的游戏";
            return;
        }
        var running = !SelectedSession.HasExited;
        var shown = Rows.Count;
        StatusText = running
            ? $"运行中 · pid {SelectedSession.ProcessId} · 显示 {shown} 行 · 缓冲 {SelectedSession.BufferedLineCount} 行"
            : $"已结束{(SelectedSession.ExitCode is { } code ? $"（退出码 {code}）" : "")} · 显示 {shown} 行";
    }

    partial void OnSelectedSessionChanged(GameSession? value) => Rebuild();
    partial void OnLevelFilterChanged(string value) => Rebuild();
    partial void OnSearchTextChanged(string value) => Rebuild();

    public string PauseButtonText => IsPaused ? "继续刷新" : "暂停刷新";

    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseButtonText));

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        StatusText = IsPaused ? "已暂停刷新（游戏仍在运行）" : "已恢复实时刷新";
        if (!IsPaused) Rebuild();
    }

    [RelayCommand]
    private void Clear()
    {
        Rows.Clear();
        lock (_gate) _pending.Clear();
        UpdateStatus();
    }

    [RelayCommand]
    private void OpenLogFile()
    {
        var path = SelectedSession?.LogPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            AppServices.Paths.OpenInExplorer(AppServices.Paths.LogsDir);
            return;
        }
        if (File.Exists(path)) AppServices.Paths.OpenInExplorer(path);
        else AppServices.Paths.OpenInExplorer(AppServices.Paths.LogsDir);
    }

    [RelayCommand]
    private void KillGame()
    {
        if (SelectedSession is null) return;
        SelectedSession.Kill();
        StatusText = "已请求结束游戏进程";
    }

    /// <summary>
    /// Writes the currently visible rows to logs/live-export-*.log and reveals the file.
    /// Copying through the clipboard needs platform plumbing that changes between Avalonia
    /// versions, so the console exports instead — a file is also what bug reports ask for.
    /// </summary>
    [RelayCommand]
    private void ExportLog()
    {
        try
        {
            var dir = AppServices.Paths.LogsDir;
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"live-export-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            using (var writer = new StreamWriter(file, append: false, System.Text.Encoding.UTF8))
            {
                writer.WriteLine($"# MonoLauncher 实时日志导出 {DateTimeOffset.Now:O}");
                writer.WriteLine($"# 游戏: {SelectedSession?.InstanceName} {SelectedSession?.VersionId}");
                writer.WriteLine($"# pid: {SelectedSession?.ProcessId}  过滤: {LevelFilter}  搜索: {SearchText}");
                writer.WriteLine();
                foreach (var row in Rows) writer.WriteLine($"[{row.Time}] {row.Text}");
            }
            StatusText = $"已导出 {Rows.Count} 行 → {file}";
            AppServices.Paths.OpenInExplorer(file);
        }
        catch (Exception ex)
        {
            StatusText = "导出失败：" + ex.Message;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _flush.Stop();
        GameSessionRegistry.Changed -= OnRegistryChanged;
        GameSessionRegistry.LineAppended -= OnLine;
    }
}
