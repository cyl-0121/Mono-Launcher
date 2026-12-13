using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MonoLauncher.App.Services;
using MonoLauncher.Core.Launch;

namespace MonoLauncher.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly Dictionary<string, (string Title, string Subtitle)> _titles = new()
    {
        ["home"] = ("首页", "账户 / 实例 / 性能"),
        ["versions"] = ("游戏下载", "官方版本清单与安装"),
        ["instances"] = ("实例管理", "独立目录 / 启动 / 日志"),
        ["mods"] = ("Mod 管理", "扫描 / 启停 / Modrinth"),
        ["network"] = ("联机", "局域网发现 / 直连"),
        ["downloads"] = ("下载管理", "速度 / 队列 / 进度"),
        ["logs"] = ("日志", "结构化诊断"),
        ["agent"] = ("AI Agent", "多提供商 / 工具调用"),
        ["settings"] = ("设置", "Java / 内存 / 网络 / 视觉")
    };

    [ObservableProperty] private object? _currentViewModel;
    [ObservableProperty] private string _currentPage = "home";
    [ObservableProperty] private string _currentPageTitle = "首页";
    [ObservableProperty] private string _currentPageSubtitle = "";
    [ObservableProperty] private string _fpsText = "-- FPS";
    [ObservableProperty] private string _tierText = "";
    [ObservableProperty] private string _activeProfileText = "未登录";
    [ObservableProperty] private bool _isForcedUpdate;
    [ObservableProperty] private string _forcedUpdateText = "";
    [ObservableProperty] private string _forcedUpdateButtonText = "立即更新";
    [ObservableProperty] private string _forcedUpdateStatus = "";
    [ObservableProperty] private double _forcedUpdateProgress;
    [ObservableProperty] private bool _forcedUpdateBusy;

    /// <summary>Title-bar version label, taken from the assembly instead of a hard-coded "v0.9".</summary>
    public string VersionText => AppVersion.Display;

    public HomeViewModel Home { get; }
    public AgentViewModel Agent { get; }
    public VersionsViewModel Versions { get; }
    public InstancesViewModel Instances { get; }
    public ModsViewModel Mods { get; }
    public NetworkViewModel Network { get; }
    public DownloadsViewModel Downloads { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    public MainWindowViewModel()
    {
        Instances = new InstancesViewModel();
        Home = new HomeViewModel(Instances, page => Navigate(page));
        Agent = new AgentViewModel();
        Versions = new VersionsViewModel();
        Mods = new ModsViewModel();
        Network = new NetworkViewModel(Instances, page => Navigate(page));
        Downloads = new DownloadsViewModel();
        Logs = new LogsViewModel();
        Settings = new SettingsViewModel();
        TierText = PerformanceState.TierDisplay;

        // Keep the instance page's "实时日志" affordance in sync with the actual running games.
        GameSessionRegistry.Changed += () =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Instances.RefreshRunningState());

        PerformanceState.TierChanged += _ => Dispatcher.UIThread.Post(() => TierText = PerformanceState.TierDisplay);
        Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.SelectedAccount))
                ActiveProfileText = Home.SelectedAccount is null ? "未登录" : $"账户：{Home.SelectedAccount.Name}";
            if (e.PropertyName == nameof(HomeViewModel.IsForcedUpdate))
                IsForcedUpdate = Home.IsForcedUpdate;
            if (e.PropertyName is nameof(HomeViewModel.ForcedUpdateText) or nameof(HomeViewModel.IsForcedUpdate))
                ForcedUpdateText = Home.ForcedUpdateText;
            if (e.PropertyName == nameof(HomeViewModel.UpdateStatus))
                ForcedUpdateStatus = Home.UpdateStatus;
            if (e.PropertyName == nameof(HomeViewModel.UpdateProgress))
                ForcedUpdateProgress = Home.UpdateProgress;
            if (e.PropertyName == nameof(HomeViewModel.IsUpdating))
                ForcedUpdateBusy = Home.IsUpdating;
            if (e.PropertyName == nameof(HomeViewModel.UpdateButtonText))
                ForcedUpdateButtonText = Home.UpdateButtonText;
        };
        ActiveProfileText = Home.SelectedAccount is null ? "未登录" : $"账户：{Home.SelectedAccount.Name}";

        Navigate("home");
    }

    partial void OnCurrentPageChanged(string value)
    {
        if (_titles.TryGetValue(value, out var t))
        {
            CurrentPageTitle = t.Title;
            CurrentPageSubtitle = t.Subtitle;
        }
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        if (string.IsNullOrWhiteSpace(page)) return;
        CurrentPage = page;
        CurrentViewModel = page switch
        {
            "versions" => Versions,
            "instances" => Instances,
            "mods" => Mods,
            "network" => Network,
            "downloads" => Downloads,
            "logs" => Logs,
            "agent" => Agent,
            "settings" => Settings,
            _ => Home
        };

        if (page == "versions") Versions.EnsureLoaded();
        if (page == "instances") Instances.Refresh();
        if (page == "mods") Mods.RefreshAll();
        if (page == "network") Network.RefreshInstances();
        if (page == "logs") Logs.Reload();
    }

    [RelayCommand]
    private void ForceUpdate() => Home.UpdateAppCommand.Execute(null);

    public void UpdateFps(double fps)
    {
        FpsText = $"{fps:0} FPS";
        TierText = PerformanceState.TierDisplay;
    }
}
