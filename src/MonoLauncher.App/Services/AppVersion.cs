namespace MonoLauncher.App.Services;

/// <summary>
/// App-side façade over <see cref="MonoLauncher.Core.AppVersion"/> so view models can reference a
/// single name. The implementation lives in Core because the game launch arguments need it too.
/// </summary>
public static class AppVersion
{
    /// <summary>e.g. "1.0.5"</summary>
    public static string Number => MonoLauncher.Core.AppVersion.Number;

    /// <summary>e.g. "v1.0.5", shown in the title bar.</summary>
    public static string Display => MonoLauncher.Core.AppVersion.Display;
}
