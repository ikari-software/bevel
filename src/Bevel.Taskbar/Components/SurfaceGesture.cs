using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Bevel.Core.Vfs;

namespace Bevel.Taskbar.Components;

/// <summary>
/// One surface's left-button gesture: a press ends as either a tap or an OS file drag, never both.
///
/// <para>The files are named on PRESS, not when the drag starts. The OS drag must begin synchronously
/// inside the move handler, so there is no time to ask the component (possibly in another process)
/// what sits under the pointer. The bar sends <c>pressed</c>, the component answers with a
/// <see cref="DragPayloadRequest"/>, and the bar holds the resolved files until the pointer moves far
/// enough or the button comes up. A component that ignores <c>pressed</c> simply has nothing to drag.</para>
///
/// UI thread only.
/// </summary>
internal sealed class SurfaceGesture
{
    private const double MouseSlop = 4;
    private const double TouchSlop = 12;   // a fingertip or pen drifts several pixels during a tap
    private const int MaxPaths = 64;

    private readonly Control _view;
    private readonly Func<Point, SurfacePoint?> _map;
    private readonly Action<SurfacePoint?, string> _send;
    private readonly Func<PointerEventArgs, IReadOnlyList<IStorageItem>, Task> _startDrag;

    private readonly SurfaceHover _hover;
    private bool _pressed;
    private bool _moved;
    private Point _start;
    private SurfacePoint? _at;
    private Task<IReadOnlyList<IStorageItem>>? _items;

    public SurfaceGesture(
        Control view, Func<Point, SurfacePoint?> map, Action<SurfacePoint?, string> send,
        Func<PointerEventArgs, IReadOnlyList<IStorageItem>, Task> startDrag)
    {
        (_view, _map, _send, _startDrag) = (view, map, send, startDrag);
        _hover = new SurfaceHover(view, send);
        view.AddHandler(InputElement.PointerPressedEvent, OnPressed);
        view.AddHandler(InputElement.PointerMovedEvent, OnMoved);
        view.AddHandler(InputElement.PointerReleasedEvent, OnReleased);
        view.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => Reset(), RoutingStrategies.Direct);
    }

    /// <summary>True once an accepted payload's files are ready to drag.</summary>
    internal bool IsArmed => _items is { IsCompletedSuccessfully: true, Result.Count: > 0 };

    public void SetTip(string text) => _hover.SetTip(text);

    /// <summary>Accepts the component's answer to the press still in progress. Declined silently when
    /// that press is over, or when the answer is for a different one: a late reply must not make the
    /// next drag carry the previous file.</summary>
    public void Arm(SurfacePoint position, IReadOnlyList<string> paths)
    {
        if (!_pressed || _at != position) return;
        if (paths.Count > MaxPaths || !paths.All(Path.IsPathFullyQualified))
        {
            TaskbarLog.InfoOffThread($"surface drag refused: {paths.Count} path(s), over {MaxPaths} or not absolute");
            _items = null;
            return;
        }
        _items = ResolveAsync(TopLevel.GetTopLevel(_view)?.StorageProvider, paths);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed) return;
        Reset();
        _hover.HideTip();
        _pressed = true;
        _start = e.GetPosition(_view);
        _at = _map(_start);
        if (_at is not null) _send(_at, "pressed");
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) { _hover.Move(_map(e.GetPosition(_view))); return; }
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed) { Reset(); return; }

        _moved |= IsAway(e);
        // Not ready yet: keep the gesture, so a later move can still start the drag.
        if (!_moved || !IsArmed) return;

        var items = _items!.Result;
        Reset();
        _hover.Leave();   // the OS owns the pointer from here
        e.Handled = true;
        _ = RunDragAsync(e, items);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed || e.InitialPressMouseButton != MouseButton.Left) return;
        var tapped = !_moved && !IsAway(e);
        var at = _at;
        Reset();
        e.Handled = true;
        if (tapped && at is not null) _send(at, "tapped");
    }

    private bool IsAway(PointerEventArgs e)
    {
        var d = e.GetPosition(_view) - _start;
        var slop = e.Pointer.Type == PointerType.Mouse ? MouseSlop : TouchSlop;
        return Math.Abs(d.X) >= slop || Math.Abs(d.Y) >= slop;
    }

    private void Reset() => (_pressed, _moved, _at, _items) = (false, false, null, null);

    private async Task RunDragAsync(PointerEventArgs e, IReadOnlyList<IStorageItem> items)
    {
        try { await _startDrag(e, items); }
        catch (Exception ex) { TaskbarLog.Swallowed("surface file drag", ex); }
    }

    /// <summary>The real OS drag. Copy only, and one file item each with nothing else: offering Move or
    /// Link, or adding any other format, hangs the native session on macOS (bevel-u2x6).</summary>
    internal static async Task StartOsDragAsync(PointerEventArgs e, IReadOnlyList<IStorageItem> items)
    {
        var transfer = new DataTransfer();
        foreach (var item in items)
        {
            var entry = new DataTransferItem();
            entry.SetFile(item);
            transfer.Add(entry);
        }
        await DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Copy);
    }

    private static async Task<IReadOnlyList<IStorageItem>> ResolveAsync(
        IStorageProvider? provider, IReadOnlyList<string> paths)
    {
        var resolved = new List<IStorageItem>(paths.Count);
        if (provider is null) return resolved;
        try
        {
            // The disk is probed off the UI thread: a path on a dead network share can block for seconds.
            var found = await Task.Run(() => paths
                .Select(p => (Path: p, IsFolder: Directory.Exists(p)))
                .Where(p => p.IsFolder || File.Exists(p.Path)).ToList());
            foreach (var (path, isFolder) in found)
            {
                var uri = FileUri.FromPath(path);
                IStorageItem? item = isFolder
                    ? await provider.TryGetFolderFromPathAsync(uri)
                    : await provider.TryGetFileFromPathAsync(uri);
                if (item is not null) resolved.Add(item);
            }
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed("surface drag resolve", ex);
            resolved.Clear();
        }
        return resolved;
    }
}
