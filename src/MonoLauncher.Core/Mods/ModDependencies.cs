using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MonoLauncher.Core.Mods;

/// <summary>One prerequisite declared by a mod inside its metadata file.</summary>
public sealed record ModDependency(string ModId, string? VersionRange, bool Required, string Side = "BOTH")
{
    /// <summary>Human readable form: "fabric-api >=0.92.0".</summary>
    public string Display => string.IsNullOrWhiteSpace(VersionRange) ? ModId : $"{ModId} {VersionRange}";
}

/// <summary>
/// Reads the dependency section out of Fabric / Quilt / Forge / NeoForge mod metadata.
/// The archive is already open when a mod is scanned, so this never re-opens a jar.
/// </summary>
public static class ModDependencyReader
{
    /// <summary>
    /// Ids supplied by the game or the mod loader itself. They can never be "missing" because
    /// nobody downloads them from a mod platform, so they must be filtered out of the report.
    /// </summary>
    private static readonly HashSet<string> BuiltInIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft", "java", "forge", "neoforge", "fml", "javafml", "lowcodefml",
        "fabric", "fabricloader", "fabric-loader", "quilt_loader", "quiltloader", "quilt",
        "liteloader", "optifine", "mcp", "mixin", "mixinextras", "minecraftforge"
    };

    public static bool IsBuiltIn(string modId) => BuiltInIds.Contains(modId);

    /// <summary>Reads every declared dependency from an already-open mod archive.</summary>
    public static IReadOnlyList<ModDependency> ReadFromArchive(ZipArchive archive)
    {
        var list = new List<ModDependency>();
        try
        {
            var quilt = archive.GetEntry("quilt.mod.json");
            var fabric = archive.GetEntry("fabric.mod.json");
            var neoForge = archive.GetEntry("META-INF/neoforge.mods.toml");
            var forge = archive.GetEntry("META-INF/mods.toml");

            if (quilt is not null)
            {
                ParseQuilt(ReadText(quilt), list);
            }
            else if (fabric is not null)
            {
                ParseFabric(ReadText(fabric), list);
            }

            var toml = neoForge ?? forge;
            if (toml is not null) ParseForgeToml(ReadText(toml), list);
        }
        catch
        {
            // A broken metadata file must never break the mod list.
        }
        return list;
    }

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>fabric.mod.json → depends (object of id → version spec).</summary>
    private static void ParseFabric(string json, List<ModDependency> into)
    {
        var node = TryParse(json);
        if (node?["depends"] is not JsonObject depends) return;

        foreach (var (id, spec) in depends)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var range = SpecToRange(spec);
            into.Add(new ModDependency(id, range, Required: true));
        }
    }

    /// <summary>quilt.mod.json → quilt_loader.depends (array of {id, versions}).</summary>
    private static void ParseQuilt(string json, List<ModDependency> into)
    {
        var node = TryParse(json);
        if (node?["quilt_loader"]?["depends"] is not JsonArray depends) return;

        foreach (var item in depends)
        {
            var id = item?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var range = item?["versions"]?.ToString() ?? item?["version"]?.ToString();
            into.Add(new ModDependency(id!, CleanRange(range), Required: true));
        }
    }

    /// <summary>
    /// Forge / NeoForge mods.toml → one [[dependencies.&lt;owner&gt;]] block per prerequisite.
    /// NeoForge renames "mandatory" to "type"; both spellings are handled.
    /// </summary>
    private static void ParseForgeToml(string toml, List<ModDependency> into)
    {
        foreach (Match block in Regex.Matches(toml, @"\[\[dependencies\.[^\]]+\]\]([\s\S]*?)(?=\r?\n\s*\[\[|\z)"))
        {
            var body = block.Groups[1].Value;
            var modId = TomlScalar(body, "modId");
            if (string.IsNullOrWhiteSpace(modId)) continue;

            var mandatory = TomlScalar(body, "mandatory");
            var type = TomlScalar(body, "type");
            var required = true;
            if (mandatory is not null)
                required = !mandatory.Equals("false", StringComparison.OrdinalIgnoreCase);
            else if (type is not null)
                required = type.Equals("required", StringComparison.OrdinalIgnoreCase);

            var side = TomlScalar(body, "side") ?? "BOTH";
            // A server-only prerequisite is not needed by a client install.
            if (side.Equals("SERVER", StringComparison.OrdinalIgnoreCase)) continue;

            into.Add(new ModDependency(modId!, CleanRange(TomlScalar(body, "versionRange")), required, side));
        }
    }

    private static JsonNode? TryParse(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Turns a Fabric version spec ("*", ">=0.92.0", ["&gt;=1.0","&lt;2.0"]) into display text.</summary>
    private static string? SpecToRange(JsonNode? spec) => spec switch
    {
        null => null,
        JsonArray arr => CleanRange(string.Join(", ", arr.Select(x => x?.GetValue<string>() ?? ""))),
        JsonValue value => value.TryGetValue<string>(out var text) ? CleanRange(text) : null,
        _ => CleanRange(spec.ToString())
    };

    /// <summary>"*" and empty mean "any version", which is not worth showing in the UI.</summary>
    private static string? CleanRange(string? range)
    {
        if (string.IsNullOrWhiteSpace(range)) return null;
        var trimmed = range.Trim();
        return trimmed is "*" or "" ? null : trimmed;
    }

    /// <summary>Reads `key = "value"`, `key = 'value'` or a bare `key = true` out of a TOML blob.</summary>
    private static string? TomlScalar(string toml, string key)
    {
        var quoted = Regex.Match(toml, $@"^\s*{Regex.Escape(key)}\s*=\s*""([^""]*)""", RegexOptions.Multiline);
        if (quoted.Success) return quoted.Groups[1].Value;

        var single = Regex.Match(toml, $@"^\s*{Regex.Escape(key)}\s*=\s*'([^']*)'", RegexOptions.Multiline);
        if (single.Success) return single.Groups[1].Value;

        var bare = Regex.Match(toml, $@"^\s*{Regex.Escape(key)}\s*=\s*([A-Za-z0-9_.+-]+)", RegexOptions.Multiline);
        return bare.Success ? bare.Groups[1].Value : null;
    }
}
