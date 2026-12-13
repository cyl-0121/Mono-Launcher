using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MonoLauncher.App.Services;
using MonoLauncher.Core.Deploy;
using MonoLauncher.Core.Java;

namespace MonoLauncher.App.ViewModels;

/// <summary>Drives the one-click "deploy a playable environment" pipeline from the UI.</summary>
public sealed partial class EnvironmentDeployViewModel : ObservableObject
{
    private bool _versionsLoaded;

    public ObservableCollection<string> Versions { get; } = new();
    public ObservableCollection<string> Loaders { get; } = new()
        { "vanilla", "fabric", "quilt", "neoforge", "forge" };

    [ObservableProperty] private string? _version;
    [ObservableProperty] private string _loader = "fabric";
    [ObservableProperty] private string _instanceName = "";
    [ObservableProperty] private bool _installFabricApi = true;
    [ObservableProperty] private bool _optimizeMemory = true;
    [ObservableProperty] private bool _isDeploying;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _hasSummary;
    [ObservableProperty] private string _memoryHint = "";

    partial void OnSummaryChanged(string value) => HasSummary = !string.IsNullOrWhiteSpace(value);

    public bool CanDeploy => !IsDeploying && !string.IsNullOrWhiteSpace(Version);

    /// <summary>Raised after a successful deploy so views can refresh instance lists.</summary>
    public event Action? Deployed;

    public EnvironmentDeployViewModel()
    {
        // Offline fallback so the picker is usable before the manifest arrives.
        foreach (var v in new[] { "1.21.1", "1.21.4", "1.20.1", "1.19.2", "1.18.2", "1.16.5", "1.12.2", "1.8.9" })
            Versions.Add(v);
        Version = Versions.FirstOrDefault();
        RefreshMemoryHint();
    }

    /// <summary>
    /// Fills the version picker from the official manifest. Previously it was an eight-entry
    /// hard-coded array, so anything Mojang released afterwards could not be deployed at all.
    /// </summary>
    public async Task LoadVersionsAsync()
    {
        if (_versionsLoaded) return;
        _versionsLoaded = true;
        try
        {
            var manifest = await AppServices.Versions.GetManifestAsync().ConfigureAwait(true);
            var releases = manifest.Versions
                .Where(v => v.Type == "release")
                .Select(v => v.Id)
                .ToList();
            if (releases.Count == 0) return;

            var keep = Version;
            Versions.Clear();
            foreach (var id in releases) Versions.Add(id);
            // Keep the user's choice if it still exists, otherwise default to the newest release.
            Version = keep is not null && Versions.Contains(keep) ? keep : Versions.FirstOrDefault();
            AppServices.Log.Info("deploy", $"版本列表已从官方清单刷新，共 {releases.Count} 个正式版");
        }
        catch (Exception ex)
        {
            // Keep the built-in fallback list rather than leaving the picker empty.
            AppServices.Log.Warn("deploy", "版本清单获取失败，沿用内置列表：" + ex.Message);
        }
    }

    /// <summary>Recomputes the memory hint with PCL's algorithm for the currently chosen loader.</summary>
    private void RefreshMemoryHint()
    {
        var modable = Loader is not (null or "" or "vanilla");
        var plan = MemoryAdvisor.Recommend(modCount: 0, modable: modable, javaMajor: 21,
            gcMode: (GcMode)Math.Clamp(AppServices.Settings.Current.GcMode, 0, 4));
        var collector = plan.GcArguments?.Any(a => a.Contains("UseZGC", StringComparison.Ordinal)) == true ? "ZGC" : "G1GC";
        MemoryHint = $"本机内存 {plan.TotalText}（可用 {plan.FreeText}），PCL 算法将分配约 {plan.MaxText}，GC 策略 {collector}";
    }

    partial void OnIsDeployingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDeploy));
        // Without this the button never greys out and a double click starts two pipelines.
        DeployCommand.NotifyCanExecuteChanged();
    }

    partial void OnVersionChanged(string? value)
    {
        OnPropertyChanged(nameof(CanDeploy));
        DeployCommand.NotifyCanExecuteChanged();
    }

    partial void OnLoaderChanged(string value) => RefreshMemoryHint();

    [RelayCommand(CanExecute = nameof(CanDeploy))]
    private async Task DeployAsync()
    {
        // Re-entrancy guard: the command's CanExecute alone cannot stop a very fast double click.
        if (IsDeploying) return;
        IsDeploying = true;
        ErrorText = null;
        Summary = "";
        StatusText = "开始部署…";
        try
        {
            var progress = new Progress<string>(s => StatusText = s);
            var result = await AppServices.Deployer.DeployAsync(
                Version!.Trim(), Loader, string.IsNullOrWhiteSpace(InstanceName) ? null : InstanceName.Trim(),
                InstallFabricApi, OptimizeMemory, progress).ConfigureAwait(true);
            Summary = result.Summary;
            StatusText = "部署完成，可以直接启动了";
            AppServices.Log.Info("deploy", $"一键部署 {result.Instance.Name}（{result.Instance.VersionId}）");
            Deployed?.Invoke();
        }
        catch (Exception ex)
        {
            ErrorText = "部署失败：" + ex.Message;
            StatusText = "部署失败";
            AppServices.Log.Error("deploy", "一键部署失败", ex);
        }
        finally
        {
            IsDeploying = false;
        }
    }
}
