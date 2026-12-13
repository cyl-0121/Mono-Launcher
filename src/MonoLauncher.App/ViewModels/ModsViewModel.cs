using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MonoLauncher.App.Services;
using MonoLauncher.Core.Mods;

namespace MonoLauncher.App.ViewModels;

public sealed partial class ModItem : ObservableObject
{
    public required ModEntry Entry { get; init; }
    public string Name => Entry.Name;
    public string Version => string.IsNullOrWhiteSpace(Entry.Version) ? "-" : Entry.Version;
    public string FileName => Entry.FileName;
    public string Loader => Entry.Loader;
    public string SizeText => Entry.SizeText;
    public bool Enabled => Entry.Enabled;

    /// <summary>"2 个前置" badge; empty when the mod declares none or is disabled.</summary>
    public string DependencyText
    {
        get
        {
            var count = Entry.RequiredDependencies.Count;
            if (!Entry.Enabled || count == 0) return "";
            return $"{count} 个前置";
        }
    }

    public bool HasDependencies => DependencyText.Length > 0;

    [ObservableProperty] private bool _isBusy;
}

/// <summary>One row of the missing-prerequisite panel.</summary>
public sealed partial class MissingDependencyItem : ObservableObject
{
    public required MissingDependency Missing { get; init; }

    public string Title => string.IsNullOrWhiteSpace(Missing.ProjectTitle) ? Missing.ModId : Missing.ProjectTitle!;
    public string ModId => Missing.ModId;
    public string RangeText => Missing.RangeText;
    public string RequiredByText => $"被 {Missing.RequiredByText} 需要";
    /// <summary>Explains why a one-click install is not offered for this row.</summary>
    public string LookupNotice => Missing.IsResolved ? "" : (string.IsNullOrWhiteSpace(Missing.LookupError) ? "" : Missing.LookupError);
    public bool CanInstall => Missing.IsResolved;
    public bool HasNotice => LookupNotice.Length > 0;

    [ObservableProperty] private bool _isInstalling;
}

public sealed record ModSearchItem(ModrinthProject Project)
{
    public string Title => Project.Title;
    public string Description => Project.Description;
    public string DownloadsText => Project.Downloads >= 1_000_000
        ? $"{Project.Downloads / 1_000_000.0:0.0}M"
        : Project.Downloads >= 1000 ? $"{Project.Downloads / 1000.0:0}K" : Project.Downloads.ToString();
}

public sealed partial class ModsViewModel : ObservableObject
{
    private readonly ModManager _manager = AppServices.Mods;
    private readonly ModDependencyScanner _scanner = new(AppServices.Modrinth);

    public ObservableCollection<InstanceItem> Instances { get; } = new();
    public ObservableCollection<ModItem> Mods { get; } = new();
    public ObservableCollection<ModSearchItem> SearchResults { get; } = new();

    [ObservableProperty] private InstanceItem? _selectedInstance;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private ModSearchItem? _selectedSearchItem;
    [ObservableProperty] private string _translation = "";
    [ObservableProperty] private bool _hasTranslation;
    [ObservableProperty] private bool _isBusy;

    // Missing prerequisite detection ("自动检测缺失的前置 Mod")
    public ObservableCollection<MissingDependencyItem> MissingDependencies { get; } = new();
    [ObservableProperty] private string _dependencySummary = "";
    [ObservableProperty] private bool _hasMissingDependencies;
    [ObservableProperty] private bool _isCheckingDependencies;
    [ObservableProperty] private bool _allDependenciesMet;
    [ObservableProperty] private string _dependencyDetail = "";

    partial void OnTranslationChanged(string value) => HasTranslation = !string.IsNullOrWhiteSpace(value);

    public bool CanAct => !IsBusy;
    public bool HasSelection => SelectedSearchItem is not null && !IsBusy;

    public ModsViewModel()
    {
        RefreshInstances();
    }

    public void RefreshInstances()
    {
        var selectedId = SelectedInstance?.Record.Id;
        Instances.Clear();
        foreach (var rec in AppServices.Instances.List())
            Instances.Add(new InstanceItem { Record = rec });
        SelectedInstance = Instances.FirstOrDefault(i => i.Record.Id == selectedId) ?? Instances.FirstOrDefault();
    }

    partial void OnSelectedInstanceChanged(InstanceItem? value) => RefreshMods();
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAct));
        OnPropertyChanged(nameof(HasSelection));
        InstallWithDepsCommand.NotifyCanExecuteChanged();
        TranslateSelectedCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedSearchItemChanged(ModSearchItem? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        InstallWithDepsCommand.NotifyCanExecuteChanged();
        TranslateSelectedCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
    }

    public void RefreshMods()
    {
        Mods.Clear();
        if (SelectedInstance is null)
        {
            StatusText = "请先创建或选择一个实例";
            // Still explain the empty prerequisite panel instead of leaving it blank.
            MissingDependencies.Clear();
            HasMissingDependencies = false;
            AllDependenciesMet = false;
            DependencySummary = "先选择一个实例，再点「检测前置」";
            DependencyDetail = "会读取每个 Mod 的 fabric.mod.json / mods.toml，列出缺少的前置。";
            return;
        }
        var dir = Path.Combine(AppServices.Instances.GameDirectory(SelectedInstance.Record), "mods");
        foreach (var entry in _manager.Scan(dir))
            Mods.Add(new ModItem { Entry = entry });
        StatusText = $"{Mods.Count} 个 Mod · {Mods.Count(m => m.Enabled)} 个启用";
        // The prerequisite panel is derived from the same scan, so it is refreshed together.
        RefreshDependenciesFromScan();
    }

    /// <summary>
    /// Offline part of the missing-prerequisite check: uses the mods already scanned for the
    /// list, so opening the page never triggers extra disk IO.
    /// </summary>
    private void RefreshDependenciesFromScan()
    {
        var entries = Mods.Select(m => m.Entry).ToList();
        var report = _scanner.Analyse(entries);
        ApplyDependencyReport(report, resolved: false);
    }

    private void ApplyDependencyReport(MissingDependencyReport report, bool resolved)
    {
        MissingDependencies.Clear();
        foreach (var missing in report.Missing)
            MissingDependencies.Add(new MissingDependencyItem { Missing = missing });

        HasMissingDependencies = MissingDependencies.Count > 0;
        AllDependenciesMet = report.ScannedMods > 0 && !HasMissingDependencies;
        DependencySummary = report.Summary;

        var detail = new List<string>();
        if (report.ScannedMods == 0) detail.Add("该实例的 mods 目录里没有已启用的 Mod。");
        if (report.DisabledSkipped > 0) detail.Add($"已跳过 {report.DisabledSkipped} 个禁用的 Mod。");
        if (resolved && HasMissingDependencies)
        {
            var unknown = report.Missing.Count(m => !m.IsResolved);
            if (unknown > 0) detail.Add($"{unknown} 个前置在 Modrinth 上找不到，可能是整合包内置库。");
        }
        DependencyDetail = string.Join(" ", detail);
    }

    /// <summary>
    /// Full check: re-scans the folder, then asks Modrinth for the real project behind each
    /// missing id so the user sees a name and can install it in one click.
    /// </summary>
    [RelayCommand]
    private async Task CheckDependenciesAsync()
    {
        if (SelectedInstance is null)
        {
            ErrorText = "请先选择实例";
            return;
        }
        if (IsCheckingDependencies) return;
        IsCheckingDependencies = true;
        ErrorText = null;
        DependencySummary = "正在检测前置…";
        try
        {
            var report = await _scanner
                .ScanInstanceAsync(SelectedInstance.Record, _manager, AppServices.Instances)
                .ConfigureAwait(true);
            ApplyDependencyReport(report, resolved: true);
            StatusText = report.Summary;
            AppServices.Log.Info("mods", $"前置检测：{report.Summary}");
        }
        catch (Exception ex)
        {
            ErrorText = "前置检测失败：" + ex.Message;
            DependencySummary = "前置检测失败";
            AppServices.Log.Error("mods", "前置检测失败", ex);
        }
        finally
        {
            IsCheckingDependencies = false;
        }
    }

    /// <summary>Installs one missing prerequisite (plus its own prerequisites) from Modrinth.</summary>
    [RelayCommand]
    private async Task InstallDependencyAsync(MissingDependencyItem? item)
    {
        if (item is null || SelectedInstance is null || !item.Missing.IsResolved) return;
        if (item.IsInstalling) return;

        item.IsInstalling = true;
        ErrorText = null;
        try
        {
            var rec = SelectedInstance.Record;
            var loader = rec.Loader is null or "vanilla" ? null : rec.Loader;
            var modsDir = Path.Combine(AppServices.Instances.GameDirectory(rec), "mods");
            // ModInstaller walks the dependency graph itself, so a prerequisite's own
            // prerequisites come along automatically.
            var report = await AppServices.ModsInstaller.InstallAsync(
                modsDir,
                item.Missing.ProjectId ?? item.Missing.ModId,
                rec.MinecraftVersion,
                loader,
                new Progress<string>(s => StatusText = s)).ConfigureAwait(true);
            StatusText = $"已安装前置 {item.Title}：{report.Summary}";
            AppServices.Log.Info("mods", $"安装缺失前置 {item.Missing.ModId}：{report.Summary}");
            RefreshMods();
            await CheckDependenciesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorText = $"安装前置 {item.Title} 失败：{ex.Message}";
            AppServices.Log.Error("mods", "安装缺失前置失败", ex);
        }
        finally
        {
            item.IsInstalling = false;
        }
    }

    [RelayCommand]
    public void RefreshAll()
    {
        RefreshInstances();
        RefreshMods();
    }

    [RelayCommand]
    private void Toggle(ModItem? item)
    {
        if (item is null) return;
        if (_manager.SetEnabled(item.Entry, !item.Enabled))
        {
            RefreshMods();
            StatusText = $"{(item.Enabled ? "已禁用" : "已启用")} {item.Name}";
        }
        else
        {
            ErrorText = "操作失败：文件可能被占用";
        }
    }

    [RelayCommand]
    private void Delete(ModItem? item)
    {
        if (item is null) return;
        var moved = _manager.MoveToTrash(item.Entry);
        RefreshMods();
        StatusText = moved is null ? "删除失败" : $"已移入回收站：{moved}";
    }

    [RelayCommand]
    private void OpenModsFolder()
    {
        if (SelectedInstance is null) return;
        var dir = Path.Combine(AppServices.Instances.GameDirectory(SelectedInstance.Record), "mods");
        Directory.CreateDirectory(dir);
        AppServices.Paths.OpenInExplorer(dir);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (SelectedInstance is null)
        {
            ErrorText = "请先选择实例";
            return;
        }
        if (string.IsNullOrWhiteSpace(SearchQuery)) return;
        IsSearching = true;
        ErrorText = null;
        StatusText = "正在搜索 Modrinth…";
        try
        {
            var rec = SelectedInstance.Record;
            var loader = rec.Loader is null or "vanilla" ? null : rec.Loader;
            var results = await AppServices.Modrinth.SearchAsync(SearchQuery, rec.MinecraftVersion, loader, 12);
            SearchResults.Clear();
            foreach (var r in results) SearchResults.Add(new ModSearchItem(r));
            StatusText = results.Count == 0 ? "没有找到兼容的 Mod" : $"找到 {results.Count} 个结果";
        }
        catch (Exception ex)
        {
            ErrorText = "搜索失败：" + ex.Message;
            StatusText = "搜索失败";
        }
        finally
        {
            IsSearching = false;
        }
    }

    /// <summary>Installs the selected Mod AND every required prerequisite via ModInstaller.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task InstallWithDepsAsync()
    {
        if (SelectedInstance is null || SelectedSearchItem is null) return;
        var project = SelectedSearchItem.Project;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var rec = SelectedInstance.Record;
            var loader = rec.Loader is null or "vanilla" ? null : rec.Loader;
            var modsDir = Path.Combine(AppServices.Instances.GameDirectory(rec), "mods");
            StatusText = $"安装 {project.Title}（含前置）…";
            var report = await AppServices.ModsInstaller.InstallAsync(
                modsDir, string.IsNullOrWhiteSpace(project.Id) ? project.Slug : project.Id,
                rec.MinecraftVersion, loader, new Progress<string>(s => StatusText = s)).ConfigureAwait(true);
            RefreshMods();
            StatusText = report.Summary;
            AppServices.Log.Info("mods", report.Summary);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "安装失败";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Asks the configured AI provider to translate the selected Mod's intro into Chinese.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task TranslateSelectedAsync()
    {
        if (SelectedSearchItem is null) return;
        var project = SelectedSearchItem.Project;
        IsBusy = true;
        ErrorText = null;
        Translation = "";
        try
        {
            StatusText = $"获取 {project.Title} 完整介绍…";
            var detail = await AppServices.Modrinth.GetProjectAsync(
                string.IsNullOrWhiteSpace(project.Id) ? project.Slug : project.Id).ConfigureAwait(true);
            if (detail is null) throw new InvalidOperationException("没有找到项目详情");

            StatusText = "AI 翻译中…";
            var prompt = "把下面的 Minecraft Mod 介绍翻译成简体中文，保留专有名词与格式，只输出译文：\n\n" +
                         (detail.Body.Length > 4000 ? detail.Body[..4000] : detail.Body);
            // Uses the saved provider, so it works even if the AI page was never opened.
            Translation = (await AppServices.QuickChatAsync(prompt).ConfigureAwait(true)).Trim();
            StatusText = "翻译完成";
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "翻译失败";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task InstallSelectedAsync()
    {
        if (SelectedInstance is null || SelectedSearchItem is null) return;
        try
        {
            var rec = SelectedInstance.Record;
            var loader = rec.Loader is null or "vanilla" ? null : rec.Loader;
            StatusText = $"获取 {SelectedSearchItem.Title} 的兼容版本…";
            var versions = await AppServices.Modrinth.GetVersionsAsync(
                SelectedSearchItem.Project.Id, rec.MinecraftVersion, loader);
            var version = versions.FirstOrDefault()
                          ?? throw new InvalidOperationException("没有兼容当前版本与 Loader 的文件");
            var file = version.PrimaryFile ?? throw new InvalidOperationException("该版本没有可下载文件");

            var tempDir = Path.Combine(AppServices.Paths.CacheDir, "mods");
            Directory.CreateDirectory(tempDir);
            var temp = Path.Combine(tempDir, file.Filename);
            StatusText = $"下载 {file.Filename}…";
            var bytes = await AppServices.Http.GetByteArrayAsync(file.Url);
            if (file.Sha1 is { Length: 40 })
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).ToLowerInvariant();
                if (!string.Equals(hash, file.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-1 校验失败，文件可能损坏");
            }
            await File.WriteAllBytesAsync(temp, bytes);

            var modsDir = Path.Combine(AppServices.Instances.GameDirectory(rec), "mods");
            var installed = _manager.InstallFile(modsDir, temp);
            RefreshMods();
            StatusText = $"已安装 {Path.GetFileName(installed)}";
            AppServices.Log.Info("mods", $"安装 Mod {file.Filename} -> {installed}");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "安装失败";
        }
    }
}
