using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Headless tests for the per-window / per-tab file-operation cancel wiring (bevel-c8g /
/// bevel-70g): closing a tab or the window disposes that tab's controller — cancelling its
/// running operations and tearing down its FileOperationService — without disturbing any other
/// tab's or window's work, and the ProgressDialog renders only its own operation's progress
/// events. Operations are parked deterministically via <see cref="ParkingConflictHandler"/> —
/// released only by cancellation, never by timing.
/// </summary>
public sealed class FileOpCancelWiringTests : IDisposable
{
    private readonly string _dir;

    public FileOpCancelWiringTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"bevel-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "dst"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "new");
        File.WriteAllText(Path.Combine(_dir, "dst", "a.txt"), "old"); // forces conflict → park
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private VfsPath P(params string[] parts) => new("file", Path.Combine(new[] { _dir }.Concat(parts).ToArray()));

    private (FileManagerWindow win, FileManagerController controller, ParkingConflictHandler handler) BuildWindow()
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var handler = new ParkingConflictHandler();
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, handler));
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetController(controller);
        win.SetSearchService(new SearchService(vfs));
        // Keep the modal ProgressDialog out of the test: the op stays in the pre-dialog window.
        win.ProgressDialogDelayMs = 600_000;
        controller.NavigateTo(new VfsPath("file", _dir));
        Dispatcher.UIThread.RunJobs();
        return (win, controller, handler);
    }

    private static void WaitUntil(Func<bool> cond, int ms = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms && !cond()) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Dispatcher.UIThread.RunJobs();
    }

    // ── tab close ──────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task Closing_a_tab_cancels_its_in_flight_operation_and_disposes_its_service()
    {
        var (win, controller, handler) = BuildWindow();

        var task = controller.CopyAsync(new[] { P("a.txt") }, P("dst"));
        WaitUntil(() => handler.Reached.Task.IsCompleted);

        win.NewTab();                                  // tab 1 becomes active; tab 0's op keeps running
        Assert.False(task.IsCompleted);

        win.CloseTabAt(0);                             // closing the op's tab disposes its controller
        WaitUntil(() => task.IsCompleted);

        var result = await task;
        Assert.Contains(result.ItemResults, r => r.Status == FileItemResultStatus.Cancelled);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_dir, "dst", "a.txt"))); // never overwritten

        // The closed tab's service is gone: further mutations on its controller throw.
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => controller.CopyAsync(new[] { P("a.txt") }, P("dst")));
    }

    // ── what the user sees ─────────────────────────────────────────────────

    [AvaloniaFact]
    public void Cancel_in_the_progress_dialog_stops_the_operation()
    {
        var (win, controller, handler) = BuildWindow();
        win.ProgressDialogDelayMs = 0;
        win.Show();

        var task = controller.CopyAsync(new[] { P("a.txt") }, P("dst"));
        WaitUntil(() => handler.Reached.Task.IsCompleted && win.OwnedWindows.OfType<ProgressDialog>().Any());
        var cancel = win.OwnedWindows.OfType<ProgressDialog>().Single().FindControl<Button>("CancelButton")!;
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(() => task.IsCompleted && !win.OwnedWindows.Any());

        Assert.Equal(FileOpStatus.Cancelled, task.Result.Status);
        Assert.Null(task.Result.ErrorMessage);         // the user asked for this; don't report it as a problem
        Assert.Empty(win.OwnedWindows);
        win.Close();
    }

    private FileManagerWindow ShowWindowWithReplacePrompt(out FileManagerController controller)
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider(Path.Combine(_dir, "_trash")));
        var win = new FileManagerWindow { ProgressDialogDelayMs = 0 };   // the progress dialog must not cover the question
        controller = new FileManagerController(vfs, new FileOperationService(vfs, new PromptingConflictHandler(win.AskToReplaceAsync)));
        win.SetVfsRoot(vfs);
        win.SetController(controller);
        win.SetSearchService(new SearchService(vfs));
        controller.NavigateTo(P());
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return win;
    }

    private static IEnumerable<T> Dialogs<T>(Window win) where T : Window
        => win.OwnedWindows.SelectMany(w => Dialogs<T>(w).Prepend(w as T)).OfType<T>();

    private static void Press(Window dialog, string label)
        => ((IEnumerable<Avalonia.LogicalTree.ILogical>)Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(dialog))
            .OfType<Button>().Single(b => (b.Content as string) == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaTheory]
    [InlineData("_Yes", "new")]
    [InlineData("_No", "old")]
    [InlineData("Cancel", "old")]
    public void A_name_clash_asks_which_file_to_keep(string answer, string expected)
    {
        var win = ShowWindowWithReplacePrompt(out var controller);
        var task = controller.CopyAsync(new[] { P("a.txt") }, P("dst"));
        WaitUntil(() => Dialogs<Bevel.FileManager.Components.ReplaceDialog>(win).Any());

        Press(Dialogs<Bevel.FileManager.Components.ReplaceDialog>(win).Single(), answer);
        WaitUntil(() => task.IsCompleted && !win.OwnedWindows.Any());

        Assert.Equal(expected, File.ReadAllText(Path.Combine(_dir, "dst", "a.txt")));
        Assert.Null(task.Result.ErrorMessage);
        win.Close();
    }

    [AvaloniaTheory]
    [InlineData("Delete", false)]
    [InlineData("Cancel", true)]
    public void Permanent_delete_asks_first(string answer, bool kept)
    {
        var win = ShowWindowWithReplacePrompt(out _);
        WaitUntil(() => win.ItemView.HasItems);
        win.ItemView.SelectAll();
        win.RaiseEvent(new Avalonia.Input.KeyEventArgs
        {
            RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Delete,
            KeyModifiers = Avalonia.Input.KeyModifiers.Shift,
        });
        WaitUntil(() => Dialogs<Bevel.UI.ConfirmDialog>(win).Any());
        Assert.True(File.Exists(Path.Combine(_dir, "a.txt")));

        Press(Dialogs<Bevel.UI.ConfirmDialog>(win).Single(), answer);
        WaitUntil(() => !win.OwnedWindows.Any() && File.Exists(Path.Combine(_dir, "a.txt")) == kept);

        Assert.Equal(kept, File.Exists(Path.Combine(_dir, "a.txt")));
        win.Close();
    }

    [AvaloniaFact]
    public void AltGr_letters_do_not_undo()
    {
        var win = ShowWindowWithReplacePrompt(out var controller);
        var rename = controller.RenameAsync(P("a.txt"), "b.txt");
        WaitUntil(() => rename.IsCompleted);
        void Z(Avalonia.Input.KeyModifiers m) => win.RaiseEvent(new Avalonia.Input.KeyEventArgs
        { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Z, KeyModifiers = m });

        Z(Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt);
        WaitUntil(() => !controller.CanUndo, ms: 300);
        Assert.True(controller.CanUndo);

        Z(Avalonia.Input.KeyModifiers.Control);
        WaitUntil(() => File.Exists(Path.Combine(_dir, "a.txt")));
        Assert.True(File.Exists(Path.Combine(_dir, "a.txt")));
        win.Close();
    }

    [AvaloniaFact]
    public void A_paste_that_could_not_finish_tells_the_user()
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetController(controller);
        win.SetSearchService(new SearchService(vfs));
        win.ProgressDialogDelayMs = 600_000;
        controller.NavigateTo(P("dst"));
        win.Show();
        controller.SetSelection(new[] { P("a.txt") });
        controller.CopySelectionToClipboard();

        win.FindControl<Bevel.FileManager.Components.Toolbar>("Toolbar")!.Paste
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(() => win.OwnedWindows.Any());

        var dialog = Assert.IsType<Bevel.FileManager.Components.MessageDialog>(Assert.Single(win.OwnedWindows));
        Assert.Equal("Operation Incomplete", dialog.Title);
        dialog.Close();
        win.Close();
    }

    // ── window close ───────────────────────────────────────────────────────

    [AvaloniaFact]
    public void Closing_the_window_cancels_all_of_its_in_flight_operations()
    {
        var (win, controller, handler) = BuildWindow();
        win.Show();

        var task = controller.CopyAsync(new[] { P("a.txt") }, P("dst"));
        WaitUntil(() => handler.Reached.Task.IsCompleted);
        Assert.False(task.IsCompleted);

        win.Close();
        WaitUntil(() => task.IsCompleted);

        var result = task.Result;
        Assert.Contains(result.ItemResults, r => r.Status == FileItemResultStatus.Cancelled);
    }

    // ── ProgressDialog renders only its own operation ──────────────────────

    [AvaloniaFact]
    public void ProgressDialog_ignores_progress_events_from_other_operations()
    {
        var request = new CopyRequest
        {
            Sources = new[] { P("a.txt") },
            Destination = P("dst"),
            Timestamp = DateTimeOffset.UtcNow,
        };
        var dlg = new ProgressDialog(request, "a.txt", "dst") { OperationId = "op-mine" };

        FileOpProgress At(string opId, long bytes) => new()
        {
            OperationId = opId, Status = FileOpStatus.Running,
            CurrentFileIndex = 0, TotalFiles = 1,
            BytesTransferred = bytes, TotalBytes = 100,
            CurrentFileName = "a.txt",
        };

        dlg.OnProgress(At("op-other", 75));   // a concurrent tab/window's transfer
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, dlg.ProgressBar.Value);

        dlg.OnProgress(At("op-mine", 50));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(50, dlg.ProgressBar.Value);
    }
}
