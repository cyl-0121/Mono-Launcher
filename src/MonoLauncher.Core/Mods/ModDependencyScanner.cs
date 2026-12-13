using MonoLauncher.Core.Instances;

namespace MonoLauncher.Core.Mods;

/// <summary>A prerequisite that at least one enabled mod needs but the mods folder does not provide.</summary>
public sealed class MissingDependency
{
    public required string ModId { get; init; }
    /// <summary>Version ranges declared by the mods that need it (already de-duplicated).</summary>
    public List<string> VersionRanges { get; } = new();
    /// <summary>Names of the installed mods that ask for this prerequisite。</summary>
    public List<string> RequiredBy { get; } = new();
    /// <summary>Modrinth project id, filled in after the online lookup succeeds.</summary>
    public string? ProjectId { get; set; }
    public string? ProjectTitle { get; set; }
    public string? ProjectSlug { get; set; }
    /// <summary>Empty when Modrinth knows the id, null when the lookup was skipped or failed.</summary>
    public string LookupError { get; set; } = "";

    public bool IsResolved => !string.IsNullOrWhiteSpace(ProjectId);
    public string RangeText => VersionRanges.Count == 0 ? "任意版本" : string.Join(" / ", VersionRanges);
    public string RequiredByText => string.Join("、", RequiredBy);
}

public sealed class MissingDependencyReport
{
    public List<MissingDependency> Missing { get; init; } = new();
    public int ScannedMods { get; init; }
    public int DisabledSkipped { get; init; }
    public bool InstalledModsKnown { get; init; }
    /// <summary>Mods whose advertised id could not be determined (rare); reported for transparency.</summary>
    public List<string> UnknownIds { get; init; } = new();

    public bool HasMissing => Missing.Count > 0;
    public int MissingCount => Missing.Count;

    public string Summary => ScannedMods == 0
        ? "没有扫描到已启用的 Mod"
        : Missing.Count == 0
            ? $"前置完整：{ScannedMods} 个 Mod 的依赖都已满足"
            : $"检测到 {Missing.Count} 个缺失前置（扫描 {ScannedMods} 个 Mod）";
}

/// <summary>
/// Compares每 installed mod's declared prerequisites against the ids actually provided by the
/// mods folder, then resolves the missing ones to Modrinth projects so they can be installed.
/// Disabled mods never contribute requirements and never satisfy them.
/// </summary>
public sealed class ModDependencyScanner
{
    private const int LookupBatchSize = 40;

    private readonly ModrinthService _modrinth;

    public ModDependencyScanner(ModrinthService modrinth) => _modrinth = modrinth;

    /// <summary>Pure, offline part: which declared ids have no provider in the folder.</summary>
    public MissingDependencyReport Analyse(IEnumerable<ModEntry> mods)
    {
        var all = mods.ToList();
        var enabled = all.Where(m => m.Enabled).ToList();

        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in enabled)
        {
            if (!string.IsNullOrWhiteSpace(mod.ModId)) provided.Add(mod.ModId);
            // Fabric/Quilt mods also publish "provides" aliases in their file name, e.g.
            // "fabric-api-0.92.0.jar"; the ModId above already covers the canonical id.
        }
        // The loader's own ids can never be downloaded, never report them.
        foreach (var builtIn in provided.Where(ModDependencyReader.IsBuiltIn).ToList())
            provided.Remove(builtIn);

        var map = new Dictionary<string, MissingDependency>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();

        foreach (var mod in enabled)
        {
            if (string.IsNullOrWhiteSpace(mod.ModId) && mod.RequiredDependencies.Count > 0)
                unknown.Add(mod.FileName);

            foreach (var dep in mod.RequiredDependencies)
            {
                if (provided.Contains(dep.ModId)) continue;
                if (!map.TryGetValue(dep.ModId, out var entry))
                {
                    entry = new MissingDependency { ModId = dep.ModId };
                    map[dep.ModId] = entry;
                }
                if (!string.IsNullOrWhiteSpace(dep.VersionRange) &&
                    !entry.VersionRanges.Contains(dep.VersionRange))
                    entry.VersionRanges.Add(dep.VersionRange);
                if (!entry.RequiredBy.Contains(mod.Name)) entry.RequiredBy.Add(mod.Name);
            }
        }

        return new MissingDependencyReport
        {
            Missing = map.Values.OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase).ToList(),
            ScannedMods = enabled.Count,
            DisabledSkipped = all.Count - enabled.Count,
            InstalledModsKnown = true,
            UnknownIds = unknown
        };
    }

    /// <summary>
    /// Looks up每 missing id on Modrinth so the UI can show a real name and offer one-click
    /// install. Network failures leave <see cref="MissingDependency.LookupError"/> set instead of
    /// dropping the entry — the id is still useful information.
    /// </summary>
    public async Task ResolveAsync(MissingDependencyReport report, CancellationToken ct = default)
    {
        var pending = report.Missing.Where(m => m.ProjectId is null).ToList();
        if (pending.Count == 0) return;

        for (var start = 0; start < pending.Count; start += LookupBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = pending.Skip(start).Take(LookupBatchSize).ToList();
            var ids = batch.Select(m => m.ModId).ToList();

            IReadOnlyDictionary<string, ModrinthProject> found;
            try
            {
                found = await _modrinth.GetProjectsAsync(ids, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var item in batch) item.LookupError = "Modrinth 查询失败：" + ex.Message;
                continue;
            }

            foreach (var item in batch)
            {
                if (found.TryGetValue(item.ModId, out var project))
                {
                    item.ProjectId = string.IsNullOrWhiteSpace(project.Id) ? project.Slug : project.Id;
                    item.ProjectTitle = string.IsNullOrWhiteSpace(project.Title) ? item.ModId : project.Title;
                    item.ProjectSlug = project.Slug;
                    item.LookupError = "";
                }
                else
                {
                    // Modrinth does not know this id at all (a bundled library, a fork, a typo).
                    item.LookupError = "Modrinth 上没有这个 Mod（可能是整合包内置库）";
                }
            }
        }
    }

    /// <summary>Scans one instance folder and resolves everything in a single pass.</summary>
    public async Task<MissingDependencyReport> ScanInstanceAsync(
        InstanceRecord record,
        ModManager manager,
        InstanceStore store,
        CancellationToken ct = default)
    {
        var modsDir = Path.Combine(store.GameDirectory(record), "mods");
        var entries = await Task.Run(() => manager.Scan(modsDir), ct).ConfigureAwait(false);
        var report = Analyse(entries);
        await ResolveAsync(report, ct).ConfigureAwait(false);
        return report;
    }
}
