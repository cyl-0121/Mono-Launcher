using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace MonoLauncher.App.Services;

/// <summary>
/// Some virtual display / DPI configurations create the window at logical size while Avalonia
/// renders at logical*scaling, which pushes content outside the window. This forces the native
/// window size to match the render size.
/// </summary>
public static class WindowSizing
{
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref Rect rect, uint style, bool menu, uint exStyle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    public static void Fix(Window window)
    {
        try
        {
            // SizeToContent windows size themselves; forcing a size would fight the layout.
            if (window.SizeToContent != SizeToContent.Manual) return;
            var handle = window.TryGetPlatformHandle();
            if (handle is null) return;
            var scale = window.RenderScaling;
            if (scale <= 0.01) return;

            var clientW = (int)Math.Round(window.ClientSize.Width * scale);
            var clientH = (int)Math.Round(window.ClientSize.Height * scale);
            if (clientW <= 0 || clientH <= 0) return;

            // ClientSize is the *client* area, but SetWindowPos takes the *outer* size. Comparing
            // the two directly made a perfectly correct window look 1-2 px off and then "fix" it
            // to something too small. Convert through AdjustWindowRectEx first.
            var outer = new Rect { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
            var style = (uint)GetWindowLong(handle.Handle, GwlStyle);
            // There is no "GetWindowLongPtr64" export: on 64-bit Windows the GetWindowLong entry
            // point already returns a pointer-sized value, so it is called through GetWindowLongPtr.
            var exStyle = (uint)GetWindowLongPtr(handle.Handle, GwlExStyle).ToInt64();
            var adjusted = AdjustWindowRectEx(ref outer, style, false, exStyle);
            var expectedW = outer.Right - outer.Left;
            var expectedH = outer.Bottom - outer.Top;
            if (!adjusted || expectedW <= 0 || expectedH <= 0)
            {
                expectedW = clientW;
                expectedH = clientH;
            }

            if (GetWindowRect(handle.Handle, out var actual))
            {
                var actualW = actual.Right - actual.Left;
                var actualH = actual.Bottom - actual.Top;
                // Already correct within a few pixels: nothing to do.
                if (Math.Abs(actualW - expectedW) <= 8 && Math.Abs(actualH - expectedH) <= 8)
                    return;

                // Only correct a genuinely broken geometry. On a normal DPI setup the difference
                // is a small frame; anything under 30% is not the bug this workaround targets.
                var ratioW = (double)actualW / expectedW;
                var ratioH = (double)actualH / expectedH;
                if (ratioW is > 0.7 and < 1.4 && ratioH is > 0.7 and < 1.4)
                    return;
            }

            SetWindowPos(handle.Handle, IntPtr.Zero, 0, 0, expectedW, expectedH,
                SwpNoMove | SwpNoZOrder);
            AppServices.Log.Info("layout",
                $"窗口物理尺寸已校正为 {expectedW}x{expectedH}（客户区 {clientW}x{clientH}，scale {scale}）");
        }
        catch (Exception ex)
        {
            AppServices.Log.Error("layout", "窗口尺寸校正失败", ex);
        }
    }
}
