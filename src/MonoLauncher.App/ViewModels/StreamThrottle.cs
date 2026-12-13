using System.Text;
using Avalonia.Threading;

namespace MonoLauncher.App.ViewModels;

/// <summary>
/// Coalesces streaming token deltas into a few UI updates per second.
///
/// Assigning <see cref="AgentMessage.Text"/> on every delta rebuilt the whole string and forced
/// the TextBlock to re-measure the entire paragraph, which is O(n²) over the answer length and
/// showed up as visible stutter on long replies. The text lands within one frame of the
/// interval, so it still looks like live typing.
/// </summary>
internal sealed class StreamThrottle
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(80);

    private readonly AgentMessage _target;
    private readonly StringBuilder _buffer;
    private DateTime _lastFlush = DateTime.MinValue;
    private bool _pending;

    public StreamThrottle(AgentMessage target, StringBuilder buffer)
    {
        _target = target;
        _buffer = buffer;
    }

    /// <summary>Called per delta; only schedules a flush when the interval has elapsed.</summary>
    public void Append()
    {
        _pending = true;
        var now = DateTime.UtcNow;
        if (now - _lastFlush < Interval) return;
        FlushNow();
    }

    /// <summary>Pushes the accumulated text immediately (tool calls, completion, cancellation).</summary>
    public void FlushNow()
    {
        if (!_pending) return;
        _pending = false;
        _lastFlush = DateTime.UtcNow;
        var text = _buffer.ToString();

        if (Dispatcher.UIThread.CheckAccess()) _target.Text = text;
        else Dispatcher.UIThread.Post(() => _target.Text = text);
    }
}
