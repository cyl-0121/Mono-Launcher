using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MonoLauncher.App.Services;
using MonoLauncher.Core.Auth;
using MonoLauncher.Core.Instances;
using MonoLauncher.Core.Java;
using MonoLauncher.Core.Models;

namespace MonoLauncher.App.ViewModels;

public sealed partial class AccountItem : ObservableObject
{
    public required MinecraftAccount Account { get; init; }
    public string Name => Account.Name;
    public string KindText => Account.Kind == AccountKind.Microsoft ? "Microsoft" : "离线";
    public string Uuid => Account.Uuid;
    public string Initial => string.IsNullOrEmpty(Account.Name) ? "?" : Account.Name[..1].ToUpperInvariant();
    public bool IsMicrosoft => Account.Kind == AccountKind.Microsoft;
}

public sealed partial class InstanceItem : ObservableObject
{
    public required InstanceRecord Record { get; init; }
    public string Name => Record.Name;
    public string VersionText => Record.VersionId;
    public string LoaderText => Record.LoaderDisplay;
    public string LastPlayedText => Record.LastPlayedAt == default
        ? "从未启动"
        : $"上次游玩 {Record.LastPlayedAt:MM-dd HH:mm}";

    /// <summary>Compact one-line caption for the merged instance picker.</summary>
    public string PickerText
    {
        get
        {
            var loader = Record.LoaderDisplay;
            var version = Record.MinecraftVersion;
            var text = string.IsNullOrWhiteSpace(version) ? Record.VersionId : version;
            return string.IsNullOrWhiteSpace(loader) || loader == "原版" ? text : $"{text} · {loader}";
        }
    }

    /// <summary>True when this instance's version can host a dedicated server.</summary>
    public bool CanHostServer
    {
        get
        {
            // Vanilla-style ids only: a loader instance still launches a vanilla server jar.
            var id = Record.MinecraftVersion;
            return !string.IsNullOrWhiteSpace(id) && char.IsDigit(id.TrimStart()[0]);
        }
    }
}

public sealed partial class HomeViewModel : ObservableObject
{
    private readonly InstancesViewModel _instances;
    private readonly Action<string> _navigate;
    private Task? _updateCheck;
    private int _updateGate;

    public ObservableCollection<AccountItem> Accounts { get; } = new();
    public ObservableCollection<InstanceItem> Instances { get; } = new();
    public ObservableCollection<JavaRuntime> JavaRuntimes { get; } = new();

    [ObservableProperty] private AccountItem? _selectedAccount;
    [ObservableProperty] private string _newOfflineName = "";
    [ObservableProperty] private string _javaSummary = "未检测";
    [ObservableProperty] private string _instanceSummary = "还没有实例";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private InstanceItem? _selectedInstance;
    [ObservableProperty] private string _launchHint = "选择一个实例后点「启动游戏」";

    // ---- 一键开服 ----
    /// <summary>Running dedicated server, if any. Only one is tracked at a time.</summary>
    private MonoLauncher.Core.Server.ServerSession? _serverSession;
    [ObservableProperty] private bool _isServerRunning;
    [ObservableProperty] private bool _isStartingServer;
    [ObservableProperty] private string _serverStatus = "";
    [ObservableProperty] private string _serverHint = "一键开服：下载官方服务端并启动，已存在的服务端目录会直接复用。";
    [ObservableProperty] private int _serverPort = 25565;
    [ObservableProperty] private bool _acceptEula;
    [ObservableProperty] private bool _serverReady;

    // Announcement / update
    [ObservableProperty] private string _announcementTitle = "更新公告";
    [ObservableProperty] private string _announcementBody = "";
    [ObservableProperty] private string _announcementDate = "";
    [ObservableProperty] private string _updateStatus = "正在检查更新…";
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private string _updateTag = "";
    [ObservableProperty] private string _updateUrl = "";
    [ObservableProperty] private bool _isCheckingUpdate;

    public string AppVersion => AppVersion_Number;

    /// <summary>Assembly-derived version; the single source of truth for both the label and checks.</summary>
    private static string AppVersion_Number => MonoLauncher.App.Services.AppVersion.Number;

    public HomeViewModel(InstancesViewModel instances, Action<string> navigate)
    {
        _instances = instances;
        _navigate = navigate;
        DataDirectory = AppServices.Paths.Root;
        ReloadAccounts();
        ReloadInstances();
        _ = ScanJavaAsync();
        _ = LoadUpdateAsync();
    }

    /// <summary>
    /// Fetches the latest release and shows it in the announcement panel. A second call while a
    /// check is running joins the same task instead of returning immediately, so callers that
    /// need the result (the update button) can simply await it.
    /// </summary>
    public Task LoadUpdateAsync()
    {
        if (IsCheckingUpdate && _updateCheck is not null) return _updateCheck;
        _updateCheck = CheckCoreAsync();
        return _updateCheck;
    }

    private async Task CheckCoreAsync()
    {
        IsCheckingUpdate = true;
        try
        {
            UpdateStatus = "正在检查更新…";
            var info = await AppServices.Updates.CheckAsync();
            if (info is null)
            {
                var error = AppServices.Updates.LastError;
                UpdateStatus = string.IsNullOrWhiteSpace(AppServices.Settings.Current.UpdateRepository)
                    ? "未配置更新源"
                    : "更新检查失败";
                AnnouncementBody = string.IsNullOrWhiteSpace(AppServices.Settings.Current.UpdateRepository)
                    ? "在「设置」里填写 GitHub 仓库（owner/repo），启动时会自动拉取最新 Release 作为更新公告。"
                    : "暂时无法连接 GitHub，稍后可点右上角「检查更新」重试。" +
                      (string.IsNullOrWhiteSpace(error) ? "" : $"\n\n错误信息：{error}");
                AnnouncementDate = "";
                return;
            }

            AnnouncementTitle = string.IsNullOrWhiteSpace(info.Name) ? $"更新公告 {info.Tag}" : info.Name;
            AnnouncementBody = string.IsNullOrWhiteSpace(info.Body) ? "（该版本没有填写更新说明）" : info.Body;
            AnnouncementDate = info.PublishedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
            UpdateTag = info.Tag;
            UpdateUrl = info.HtmlUrl;
            UpdatePackageUrl = info.DownloadUrl;
            // Tag/URL first: the update command reads them the moment UpdateAvailable flips.
            UpdateAvailable = info.IsNewer;
            // Remember that the check completed, so the button can settle on "已是最新版本".
            UpdateChecked = true;
            ForcedUpdateText = info.Mandatory && info.IsNewer
                ? $"当前版本存在必须修复的问题，请更新到 v{info.Tag.TrimStart('v', 'V')} 后继续使用。"
                : "";
            IsForcedUpdate = info.Mandatory && info.IsNewer;
            UpdateStatus = info.IsNewer ? $"发现新版本 {info.Tag}" : "已是最新版本";
            AppServices.Log.Info("update", $"最新版本 {info.Tag}（来源 {info.Source}），是否更新={info.IsNewer}");
        }
        catch (Exception ex)
        {
            UpdateStatus = "检查更新失败：" + ex.Message;
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private Task CheckUpdateAsync() => LoadUpdateAsync();

    /// <summary>
    /// Button caption. Once the check has confirmed there is nothing to install, the button must
    /// say so — previously it kept offering "更新到 v1.0.5" while the panel already read
    /// "已是最新版本".
    /// </summary>
    public string UpdateButtonText =>
        IsUpdating ? "正在更新…"
        : IsCheckingUpdate ? "检查更新中…"
        : UpdateAvailable && !string.IsNullOrWhiteSpace(UpdateTag) ? $"更新到 v{UpdateTag.TrimStart('v', 'V')}"
        : UpdateChecked ? "已是最新版本"
        : "检查并更新";

    /// <summary>True once a check has completed and concluded that the build is current.</summary>
    [ObservableProperty] private bool _updateChecked;

    [ObservableProperty] private bool _isUpdating;
    [ObservableProperty] private string? _updatePackageUrl;
    [ObservableProperty] private bool _isForcedUpdate;
    [ObservableProperty] private string _forcedUpdateText = "";
    [ObservableProperty] private double _updateProgress;

    partial void OnUpdateTagChanged(string value)
    {
        OnPropertyChanged(nameof(UpdateButtonText));
        UpdateAppCommand.NotifyCanExecuteChanged();
    }

    partial void OnUpdateCheckedChanged(bool value)
    {
        OnPropertyChanged(nameof(UpdateButtonText));
        UpdateAppCommand.NotifyCanExecuteChanged();
    }

    partial void OnUpdateAvailableChanged(bool value)
    {
        UpdateAppCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    partial void OnIsCheckingUpdateChanged(bool value)
    {
        UpdateAppCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    partial void OnIsUpdatingChanged(bool value)
    {
        UpdateAppCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    /// <summary>
    /// Only enabled while there is actually something to install. The old predicate was just
    /// !IsUpdating, so the primary button stayed clickable after the check said "already latest".
    /// The check itself is still reachable through the separate「检查更新」button.
    /// </summary>
    private bool CanUpdateApp() => !IsUpdating && UpdateAvailable;

    /// <summary>Downloads the new build, swaps the exe and restarts the app.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdateApp))]
    private async Task UpdateAppAsync()
    {
        if (IsUpdating) return;

        // The button is usable before the background check finishes: a click waits for it (or
        // starts it) instead of staying greyed out.
        if (!UpdateAvailable || string.IsNullOrWhiteSpace(UpdateTag))
        {
            UpdateStatus = "正在检查更新…";
            await LoadUpdateAsync();
        }

        if (!UpdateAvailable || string.IsNullOrWhiteSpace(UpdateTag))
        {
            UpdateStatus = string.IsNullOrWhiteSpace(UpdateTag)
                ? "暂时获取不到更新信息，请检查网络后重试"
                : $"已是最新版本（{UpdateTag}）";
            return;
        }

        if (IsUpdating || System.Threading.Interlocked.CompareExchange(ref _updateGate, 1, 0) != 0) return;
        IsUpdating = true;
        UpdateProgress = 0;
        try
        {
            // Prefer the package URL reported by the mirror; fall back to building one.
            var url = !string.IsNullOrWhiteSpace(UpdatePackageUrl)
                ? UpdatePackageUrl!
                : AppUpdater.BuildPackageUrl(
                    AppServices.Settings.Current.DownloadSiteUrl,
                    AppServices.Settings.Current.UpdateRepository,
                    UpdateTag);
            AppServices.Log.Info("update", $"开始下载更新包 {url}");

            var progress = new Progress<(double Fraction, string Stage)>(p =>
            {
                UpdateProgress = p.Fraction;
                UpdateStatus = p.Stage;
            });

            var (ok, message) = await AppUpdater.DownloadAndInstallAsync(url, progress, CancellationToken.None);
            UpdateStatus = message;
            AppServices.Log.Info("update", $"更新结果：ok={ok} {message}");

            if (ok)
            {
                await Task.Delay(900);
                (Avalonia.Application.Current?.ApplicationLifetime
                    as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            }
        }
        catch (Exception ex)
        {
            UpdateStatus = "更新失败：" + ex.Message;
            AppServices.Log.Error("update", "自动更新失败", ex);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _updateGate, 0);
            IsUpdating = false;
        }
    }

    [RelayCommand]
    private void GoDownload() => _navigate("versions");

    [RelayCommand]
    private void GoVersions() => _navigate("instances");

    [RelayCommand]
    private void OpenUpdate()
    {
        var site = AppServices.Settings.Current.DownloadSiteUrl;
        var target = string.IsNullOrWhiteSpace(site) ? UpdateUrl : site.Trim();
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppServices.Log.Error("update", "打开更新页面失败", ex);
        }
    }

    public void ReloadAccounts()
    {
        Accounts.Clear();
        foreach (var acc in AppServices.Accounts.Accounts.OrderByDescending(a => a.LastUsed))
            Accounts.Add(new AccountItem { Account = acc });
        SelectedAccount = Accounts.FirstOrDefault();
    }

    public void ReloadInstances()
    {
        _instances.Refresh();
        Instances.Clear();
        foreach (var item in _instances.Instances)
            Instances.Add(new InstanceItem { Record = item.Record });
        SelectedInstance = Instances.FirstOrDefault();
        InstanceSummary = Instances.Count == 0 ? "还没有实例" : $"{Instances.Count} 个实例";
        OnPropertyChanged(nameof(HasInstances));
        // The merged picker needs the installed-version list kept in step with the folder.
        RefreshInstalledVersions();
    }

    public bool HasInstances => Instances.Count > 0;

    [RelayCommand]
    private async Task LaunchAsync()
    {
        if (IsForcedUpdate)
        {
            LaunchHint = "当前版本需要先更新，更新后即可启动游戏。";
            _navigate("home");
            return;
        }
        if (SelectedInstance is null)
        {
            LaunchHint = "还没有实例，请先去「下载」安装版本，再在「版本列表」里创建实例";
            return;
        }
        LaunchHint = "正在启动…";
        _navigate("instances");
        await _instances.LaunchWithServerAsync(SelectedInstance, null, null);
        LaunchHint = "已发送启动请求，可在「版本列表」查看日志";
    }

    // ---------------------------------------------------------------- 一键开服

    /// <summary>
    /// Starts a dedicated server for the selected instance's Minecraft version.
    /// Downloads the official server jar when missing, writes server.properties when absent,
    /// and never touches an existing EULA file unless the user ticked the box.
    /// </summary>
    [RelayCommand]
    private async Task StartServerAsync()
    {
        if (IsStartingServer || IsServerRunning) return;
        if (SelectedInstance is null)
        {
            ServerHint = "请先选择一个实例，服务器会使用该实例的 Minecraft 版本";
            return;
        }

        IsStartingServer = true;
        ServerStatus = "";
        ServerHint = "正在准备服务端…";
        ServerReady = false;
        try
        {
            var rec = SelectedInstance.Record;
            var versionId = string.IsNullOrWhiteSpace(rec.MinecraftVersion) ? rec.VersionId : rec.MinecraftVersion;

            // The server jar comes from the vanilla version JSON, so resolve it the same way the
            // client launch does (this also pulls in inheritance from a loader profile).
            var versionJson = AppServices.Paths.VersionJson(versionId);
            if (!File.Exists(versionJson))
                versionJson = AppServices.Paths.VersionJson(rec.VersionId);
            if (!File.Exists(versionJson))
            {
                ServerHint = $"版本 {versionId} 尚未安装，请先在「下载」里安装该版本";
                return;
            }

            var raw = System.Text.Json.JsonSerializer.Deserialize<VersionInfo>(
                await File.ReadAllTextAsync(versionJson), JsonDefaults.Options)
                      ?? throw new InvalidDataException("版本 JSON 无法解析");
            var resolved = await AppServices.Versions.ResolveInheritanceAsync(raw);

            var cached = AppServices.Java.Cached;
            if (cached.Count == 0) cached = await AppServices.Java.ScanAsync(AppServices.Paths);
            var java = JavaScanner.SelectBest(cached, resolved.JavaVersion?.MajorVersion ?? 21);
            if (java is null)
            {
                ServerHint = "未找到可用的 Java 运行时，请到「设置」里指定 Java 路径";
                return;
            }

            var port = ServerPort is > 0 and < 65536 ? ServerPort : 25565;
            var memory = Math.Max(1024, AppServices.Settings.Current.MaxMemoryMb);
            var progress = new Progress<string>(s => ServerHint = s);

            var service = new MonoLauncher.Core.Server.ServerService(
                AppServices.Paths, AppServices.Versions, AppServices.Http);

            var (result, session) = await service.StartAsync(
                resolved, java, port, memory, AcceptEula,
                $"MonoLauncher · {rec.Name}", progress).ConfigureAwait(true);

            ServerStatus = string.Join(" · ", result.Steps);

            if (!result.Started)
            {
                ServerHint = result.Error ?? "服务端启动失败";
                AppServices.Log.Warn("server", "一键开服失败：" + (result.Error ?? "未知原因"));
                return;
            }

            _serverSession = session;
            IsServerRunning = true;
            ServerReady = true;
            ServerHint = $"服务端运行中（端口 {port}）· 目录 {result.Directory}";
            AppServices.Log.Info("server", $"一键开服 {versionId} 端口 {port} pid {session?.ProcessId}");

            // Watch for exit so the UI can flip back.
            _ = Task.Run(async () =>
            {
                int code;
                try { code = await (session?.WaitForExitAsync() ?? Task.FromResult(-1)); }
                catch { code = -1; }
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    IsServerRunning = false;
                    ServerReady = false;
                    ServerHint = code == 0 ? "服务端已停止" : $"服务端已退出（code {code}）";
                });
                try { session?.Dispose(); } catch { }
            });
        }
        catch (Exception ex)
        {
            ServerHint = "开服失败：" + ex.Message;
            AppServices.Log.Error("server", "一键开服异常", ex);
        }
        finally
        {
            IsStartingServer = false;
        }
    }

    [RelayCommand]
    private void StopServer()
    {
        if (_serverSession is null) return;
        // "stop" lets the server save chunks and close cleanly; kill only as a fallback.
        _serverSession.SendCommand("stop");
        ServerHint = "已发送 stop 命令，正在保存世界并关闭…";
    }

    [RelayCommand]
    private void OpenServerFolder()
    {
        var dir = _serverSession?.Directory;
        if (string.IsNullOrWhiteSpace(dir) && SelectedInstance is not null)
        {
            var versionId = string.IsNullOrWhiteSpace(SelectedInstance.Record.MinecraftVersion)
                ? SelectedInstance.Record.VersionId
                : SelectedInstance.Record.MinecraftVersion;
            dir = Path.Combine(AppServices.Paths.Root, "servers", versionId);
        }
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        AppServices.Paths.OpenInExplorer(dir);
    }

    /// <summary>True when the picked instance has a numeric Minecraft version that can host a server.</summary>
    public bool CanHostServer => SelectedInstance?.CanHostServer == true;

    // ---------------------------------------------------------------- 实例管理（并入首页）

    /// <summary>Installed version ids on disk, for the "new instance" picker.</summary>
    public ObservableCollection<string> InstalledVersions { get; } = new();

    [ObservableProperty] private string _newName = "";
    [ObservableProperty] private string? _newVersion;
    [ObservableProperty] private string _instanceStatusText = "";
    [ObservableProperty] private string? _instanceErrorText;

    private void RefreshInstalledVersions()
    {
        var keep = NewVersion;
        InstalledVersions.Clear();
        if (Directory.Exists(AppServices.Paths.VersionsDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(AppServices.Paths.VersionsDir))
            {
                var id = Path.GetFileName(dir);
                if (File.Exists(Path.Combine(dir, id + ".json"))) InstalledVersions.Add(id);
            }
        }
        NewVersion = keep is not null && InstalledVersions.Contains(keep) ? keep : InstalledVersions.FirstOrDefault();
    }

    [RelayCommand]
    private void Create()
    {
        if (string.IsNullOrWhiteSpace(NewVersion))
        {
            InstanceErrorText = "请先选择一个已安装版本（可在「下载」里安装）";
            return;
        }
        try
        {
            var name = string.IsNullOrWhiteSpace(NewName) ? NewVersion! : NewName.Trim();
            var record = AppServices.Instances.Create(name, NewVersion!, installedVersionId: NewVersion);
            NewName = "";
            ReloadInstances();
            SelectedInstance = Instances.FirstOrDefault(i => i.Record.Id == record.Id) ?? SelectedInstance;
            InstanceStatusText = $"已创建实例 {record.Name}";
            InstanceErrorText = null;
        }
        catch (Exception ex)
        {
            InstanceErrorText = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (SelectedInstance is null)
        {
            InstanceErrorText = "请先选择一个实例";
            return;
        }
        var dir = AppServices.Instances.GameDirectory(SelectedInstance.Record);
        Directory.CreateDirectory(dir);
        AppServices.Paths.OpenInExplorer(dir);
    }

    [RelayCommand]
    private void Delete()
    {
        if (SelectedInstance is null)
        {
            InstanceErrorText = "请先选择一个实例";
            return;
        }
        var rec = SelectedInstance.Record;
        try
        {
            var moved = AppServices.Instances.MoveToTrash(rec.Id);
            ReloadInstances();
            InstanceStatusText = moved is null
                ? "实例目录不存在"
                : $"已移入回收站：{moved}（存档未删除，可手动恢复）";
            InstanceErrorText = null;
        }
        catch (Exception ex)
        {
            InstanceErrorText = "删除失败：" + ex.Message;
        }
    }

    partial void OnSelectedInstanceChanged(InstanceItem? value)
    {
        OnPropertyChanged(nameof(CanHostServer));
        StartServerCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsStartingServerChanged(bool value) => StartServerCommand.NotifyCanExecuteChanged();
    partial void OnIsServerRunningChanged(bool value) => StartServerCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private async Task LoginMicrosoftAsync()
    {
        try
        {
            var account = await Dialogs.ShowMicrosoftLoginAsync();
            if (account is null) return;
            AppServices.Accounts.Upsert(account);
            ReloadAccounts();
            SelectedAccount = Accounts.FirstOrDefault(a => a.Account.Id == account.Id) ?? SelectedAccount;
            Status = $"已登录正版账户 {account.Name}";
            AppServices.Log.Info("auth", $"Microsoft 登录成功：{account.Name}");
        }
        catch (Exception ex)
        {
            Status = "登录失败：" + ex.Message;
            AppServices.Log.Error("auth", "Microsoft 登录异常", ex);
        }
    }

    [RelayCommand]
    private async Task ScanJavaAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        JavaSummary = "正在检测 Java…";
        try
        {
            var list = await AppServices.Java.ScanAsync(AppServices.Paths);
            JavaRuntimes.Clear();
            foreach (var rt in list) JavaRuntimes.Add(rt);
            JavaSummary = list.Count == 0
                ? "未找到 Java，请安装 Java 21"
                : string.Join(" · ", list.Take(3).Select(r => $"Java {r.MajorVersion}"));
            Status = list.Count == 0 ? "未找到 Java" : $"检测到 {list.Count} 个 Java 运行时";
            AppServices.Log.Info("java", $"检测到 {list.Count} 个 Java 运行时");
        }
        catch (Exception ex)
        {
            JavaSummary = "检测失败";
            Status = ex.Message;
            AppServices.Log.Error("java", "Java 检测失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void AddOfflineAccount()
    {
        try
        {
            var name = string.IsNullOrWhiteSpace(NewOfflineName) ? "Steve" : NewOfflineName.Trim();
            var account = OfflineIdentity.Create(name);
            AppServices.Accounts.Upsert(account);
            ReloadAccounts();
            SelectedAccount = Accounts.FirstOrDefault(a => a.Account.Id == account.Id);
            NewOfflineName = "";
            Status = $"已创建离线账户 {account.Name}";
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private void RemoveAccount()
    {
        if (SelectedAccount is null) return;
        AppServices.Accounts.Remove(SelectedAccount.Account.Id);
        ReloadAccounts();
        Status = "账户已移除";
    }

    [RelayCommand]
    private void OpenDataFolder() => AppServices.Paths.OpenInExplorer(AppServices.Paths.Root);
}
