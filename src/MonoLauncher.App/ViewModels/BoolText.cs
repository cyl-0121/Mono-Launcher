namespace MonoLauncher.App.ViewModels;

/// <summary>
/// Tiny static holder so XAML can pick one of two captions without a value converter.
/// Kept for future two-state captions; the live-log pause button uses a bound property instead.
/// </summary>
public static class BoolText
{
    public const string PauseText = "暂停 / 继续";
}
