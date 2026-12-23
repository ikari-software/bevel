using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Pointer hover over one surface (bevel-7ad3). The bar reports where the pointer is; the component
/// decides what is there, paints it highlighted, and may name it with a <see cref="SurfaceTipRequest"/>.
///
/// <para>Moves are limited to one per <see cref="Interval"/>, always ending with the latest position: a
/// 1000 Hz mouse would flood the bus, and a dropped last one would leave the wrong cell lit. A move is
/// sent at once when the interval has passed; only the last of a burst waits for the timer. Waiting for
/// it every time made the highlight visibly trail the pointer.</para>
///
/// <para>The tooltip is timed here, not by Avalonia's tooltip service. The service works per control, so
/// inside one surface it would leave the tip where it first opened as the pointer moved between cells.</para>
///
/// UI thread only.
/// </summary>
internal sealed class SurfaceHover
{
    // Must stay under 8 ms, the period of an ordinary 125 Hz mouse: at 8, moves that arrive a touch early
    // all fall back to the timer, which Windows rounds up to about 16 ms.
    internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(4);
    private const int MaxTipLength = 512;

    private readonly Control _view;
    private readonly Action<SurfacePoint?, string> _send;
    private readonly DispatcherTimer _moves;
    private readonly DispatcherTimer _tipDelay;
    private long _sentAt;
    private SurfacePoint? _last;
    private SurfacePoint? _pending;
    private string _tip = "";

    public SurfaceHover(Control view, Action<SurfacePoint?, string> send)
    {
        (_view, _send) = (view, send);
        ToolTip.SetServiceEnabled(view, false);
        // Input priority: the default (Background) runs only once the UI thread has nothing else to do.
        _moves = new DispatcherTimer(DispatcherPriority.Input) { Interval = Interval };
        _moves.Tick += (_, _) => Flush();
        _tipDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ToolTip.GetShowDelay(view)) };
        _tipDelay.Tick += (_, _) => { _tipDelay.Stop(); ToolTip.SetIsOpen(_view, true); };
        view.PointerExited += (_, _) => Leave();
        view.DetachedFromVisualTree += (_, _) => Leave();
    }

    public void Move(SurfacePoint? at)
    {
        if (at is null || at == (_pending ?? _last)) return;
        var entered = _last is null;
        _pending = at;
        if (entered) RestartTip();
        if (Stopwatch.GetElapsedTime(_sentAt) >= Interval) Flush();
        else _moves.Start();
    }

    public void Leave()
    {
        _moves.Stop();
        _pending = null;
        HideTip();
        if (_last is null) return;
        _last = null;
        _send(null, "pointer-left");
    }

    /// <summary>The component's name for what is under the pointer; empty for nothing.</summary>
    public void SetTip(string text)
    {
        if (text.Length > MaxTipLength) text = text[..MaxTipLength];
        if (text == _tip) return;
        _tip = text;
        HideTip();
        ToolTip.SetTip(_view, text.Length == 0 ? null : text);
        if (_last is not null) RestartTip();
    }

    public void HideTip()
    {
        _tipDelay.Stop();
        ToolTip.SetIsOpen(_view, false);
    }

    private void RestartTip()
    {
        _tipDelay.Stop();
        if (_tip.Length > 0) _tipDelay.Start();
    }

    private void Flush()
    {
        _moves.Stop();
        if (_pending is null) return;
        _sentAt = Stopwatch.GetTimestamp();
        _last = _pending;
        _pending = null;
        _send(_last, "pointer-moved");
    }
}
