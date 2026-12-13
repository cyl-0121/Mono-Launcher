using System.Reflection;

namespace MonoLauncher.Core;

/// <summary>
/// Single source of truth for the version, shared by Core and App.
///
/// The version used to be a literal in several unrelated places — "v0.9" in the title bar XAML,
/// "1.0.5" in HomeViewModel, "0.9.0" in Directory.Build.props and in -Dminecraft.launcher.version —
/// so the window kept claiming v0.9 while the update checker compared against 1.0.5.
/// Everything now reads the assembly version the build actually produced.
/// </summary>
public static class AppVersion
{
    /// <summary>e.g. "1.0.5". Falls back to "0.0.0" when the metadata is missing.</summary>
    public static string Number { get; } = Resolve();

    /// <summary>Display form for the title bar, e.g. "v1.0.5".</summary>
    public static string Display => "v" + Number;

    private static string Resolve()
    {
        // InformationalVersion is set from <Version> and may carry a "+<commit sha>" suffix.
        var assembly = typeof(AppVersion).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            var text = (plus >= 0 ? informational[..plus] : informational).Trim();
            if (text.Length > 0) return text;
        }

        var version = assembly.GetName().Version;
        if (version is null) return "0.0.0";
        // Prefer three components (1.0.5) over the four the assembly reports (1.0.5.0).
        return version.Build >= 0
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : $"{version.Major}.{version.Minor}";
    }
}
