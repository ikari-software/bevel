using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>A drag can reveal a destination, but only the destination receives files.</summary>
internal sealed class FileDragReveal
{
    internal static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(500);
    private static readonly ConditionalWeakTable<Button, FileDragReveal> Attached = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private CancellationTokenSource? _pending;

    internal FileDragReveal(Func<TimeSpan, CancellationToken, Task>? wait = null) =>
        _wait = wait ?? Task.Delay;

    internal static void CancelPending()
    {
        foreach (var binding in Attached) binding.Value.Cancel();
    }

    internal static void Wire(Button button, Func<TaskItemViewModel, bool> stillLive, Action activating, Func<int> link)
    {
        if (Attached.TryGetValue(button, out _)) return;
        var dwell = new FileDragReveal();
        Attached.Add(button, dwell);
        DragDrop.SetAllowDrop(button, true);
        button.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(DataFormat.File)) { dwell.Cancel(); return; }
            // Never promise Copy or Move. In particular don't make the source delete a file.
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            if (button.DataContext is TaskGroupViewModel group)
            {
                _ = dwell.ArmAsync(_ =>
                {
                    if (button.DataContext == group && group.Windows.Any(stillLive) &&
                        button.Flyout is { IsOpen: false } flyout) flyout.ShowAt(button);
                    return Task.CompletedTask;
                }, link);
            }
            else if (button.DataContext is TaskItemViewModel target && target.IsLocalWindow &&
                     (target.Pid > 0 || !string.IsNullOrEmpty(target.BundleId)))
            {
                int owner = target.Pid;
                var bundle = target.BundleId;
                _ = dwell.ArmAsync(async token =>
                {
                    if (target != button.DataContext || target.Pid != owner || target.BundleId != bundle ||
                        !target.IsLocalWindow || !stillLive(target) || token.IsCancellationRequested) return;
                    activating();
                    await target.ApplyLiveAsync(target.IsMinimized ? LiveWindowAction.RestoreAndActivate :
                        LiveWindowAction.Activate, token);
                    button.FindAncestorOfType<WindowPicker>()?.DismissAfterReveal();
                }, link);
            }
        });
        button.AddHandler(DragDrop.DragLeaveEvent, (_, _) => dwell.Cancel());
        button.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            dwell.Cancel();
            if (e.DataTransfer.Contains(DataFormat.File)) { e.DragEffects = DragDropEffects.None; e.Handled = true; }
        });
        button.KeyDown += (_, e) => { if (e.Key == Key.Escape) dwell.Cancel(); };
        button.DetachedFromVisualTree += (_, _) => dwell.Cancel();
        button.DataContextChanged += (_, _) => dwell.Cancel();
    }

    internal async Task ArmAsync(Func<CancellationToken, Task> invoke, Func<int>? link = null)
    {
        // DragOver repeats while stationary. Fire exactly once per entry, even on a silent refusal.
        if (_pending != null) return;
        _pending = new CancellationTokenSource();
        var token = _pending.Token;
        int? generation = link?.Invoke();
        try
        {
            await _wait(Dwell, token);
            if (!token.IsCancellationRequested && generation == link?.Invoke()) await invoke(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { TaskbarLog.Swallowed("Drag reveal", ex); }
    }

    internal void Cancel()
    {
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
        pending?.Dispose();
    }
}
