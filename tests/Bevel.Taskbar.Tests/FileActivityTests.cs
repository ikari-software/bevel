using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.App.ShellCore;
using Bevel.Core;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.Taskbar.Tests;

public sealed partial class ShellCoreIntegrationTests
{
    private static FileActivity Operation(Guid session, long window, int pid = 72, long number = 1) =>
        new(new(session, number), pid, window, FileActivityKind.Copy, FileActivityState.Running, 42, 100);

    [Fact]
    public void Operation_reports_are_bounded_ordered_and_owned_by_the_authenticated_connection()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), session = Guid.NewGuid();
        var copy = Operation(session, 333);
        var ledger = new ActivityLedger();
        Assert.True(ledger.Apply(a, new(session, 3, [copy])));
        Assert.False(ledger.Apply(b, new(session, 4, [copy])));
        Assert.False(ledger.Apply(a, new(session, 2, [])));
        Assert.False(ledger.Apply(a, new(session, 4, [copy, copy])));
        Assert.False(ledger.Apply(a, new(session, 4, [copy with { Done = 501 }])));
        Assert.False(ledger.Apply(a, new(session, 4,
            Enumerable.Range(1, ActivityLedger.BatchLimit + 1).Select(i => Operation(session, i, 72, i)).ToArray())));
        Assert.Equal(a, ledger.Owner(copy.Id));
        var error = copy with { State = FileActivityState.Failed };
        Assert.True(ledger.Apply(a, new(session, 4, [error])));
        Assert.False(ledger.Apply(a, new(session, 5, [copy])));
        Assert.True(ledger.Apply(a, new(session, 6, [error])));
        Assert.Null(ledger.Owner(copy.Id));
        Assert.Equal(error, Assert.Single(ledger.Snapshot().Operations!));
        for (int i = 2; i < 250; i++)
            Assert.True(ledger.Apply(a, new(session, i + 10, [error with { Id = new(session, i) }])));
        Assert.Equal(ActivityLedger.BatchLimit, ledger.Snapshot().Operations!.Length);
    }

    [AvaloniaFact]
    public async Task Operations_match_pid_and_window_and_group_without_attaching_to_a_recycled_button()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        TaskItemViewModel Window(string id, int pid) =>
            new(Win(id, "Filer") with { Pid = pid }, new StubWindowManager());
        var first = Window("101", 45);
        var other = Window("102", 45);
        var second = Window("103", 66);
        model.Windows.Add(first);
        model.Windows.Add(other);
        var op1 = Operation(Guid.NewGuid(), 101, 45);
        var op2 = Operation(Guid.NewGuid(), 103, 66) with { Done = 0, Total = 0 };
        model.Activity.Apply([op1, op2, Operation(Guid.NewGuid(), 102, 99)]);
        model.Windows.Add(second);
        Assert.Equal(42, first.Progress.Percent);
        Assert.False(other.Progress.Visible);
        Assert.True(second.Progress.Indeterminate);
        var group = new TaskGroupViewModel("Filer");
        group.SyncChildren([first, other, second]);
        Assert.True(group.Progress.Indeterminate);
        Assert.Contains("2 file operations", group.StatusText);
        FileActivityId? opened = null;
        model.Activity.ShowOperation = id => { opened = id; return Task.FromResult(true); };
        var allowed = new List<(int Pid, bool Sent)>();
        model.Activity.AllowForeground = pid => allowed.Add((pid, opened != null));
        await first.SelectWindowAsync();
        Assert.Equal(op1.Id, opened);
        Assert.Equal([(op1.Pid, false)], allowed); // before the request, while the taskbar may still grant it
        model.Activity.Apply([op1, op2 with { Total = 20, Done = 10 }]);
        Assert.Equal(46, group.Progress.Percent);
        model.Windows.Remove(first);
        var replacement = Window("101", 45);
        model.Windows.Add(replacement);
        Assert.False(first.Progress.Visible);
        Assert.False(replacement.Progress.Visible);
        model.Activity.Disconnected();
        Assert.Empty(model.Activity.Running);
        Assert.False(await model.Activity.ShowAsync(op2.Id));
        Assert.False(group.Progress.Visible);
    }

    [Fact]
    public async Task Operation_snapshots_survive_resync_and_expire_on_disconnect_without_stale_actions()
    {
        var path = NewSocketPath();
        var nonce = NewNonce();
        var pal = new ControllablePal();
        await using var server = new ShellCoreServer(pal, pal, pal, new StubSettings(), path, nonce);
        await server.StartAsync(Ct);
        await using var bar = new ShellCoreClient(path, nonce);
        var seen = new ConcurrentQueue<FileActivity[]>();
        bar.EventReceived += e => { if (e.Operations != null) seen.Enqueue(e.Operations); };
        await bar.StartSessionAsync(Ct);
        await using var filerB = new ShellCoreClient(path, nonce);
        var opA = Operation(Guid.NewGuid(), 10);
        var opB = Operation(Guid.NewGuid(), 11, 99);
        static CoreCommand Report(FileActivity op) => new(CoreCommandKind.ReportOperations,
            Activity: new(op.Id.Session, 1, [op]));
        var show = new CoreCommand(CoreCommandKind.ShowOperation, ShowOperation: opA.Id);
        await using (var filerA = new ShellCoreClient(path, nonce))
        {
            var received = new ConcurrentQueue<FileActivityId>();
            filerA.EventReceived += e => { if (e.ShowOperation is { } id) received.Enqueue(id); };
            Assert.True((await filerA.SendAsync(Report(opA), Ct)).Ok);
            Assert.True((await filerB.SendAsync(Report(opB), Ct)).Ok);
            await WaitFor(() => seen.Any(s => s.Length == 2), "two distinct Filers");
            await bar.SendAsync(new(CoreCommandKind.Resync), Ct);
            await WaitFor(() => seen.Count(s => s.Length == 2) == 2, "repeat snapshot after a gap");
            Assert.True((await bar.SendAsync(show, Ct)).Ok);
            await WaitFor(() => received.TryPeek(out _), "the owner receives Show");
            Assert.Equal(opA.Id, Assert.Single(received));
        }
        await WaitFor(() => seen.Last() is [var item] && item == opB, "drop disconnected Filer only");
        Assert.False((await bar.SendAsync(show, Ct)).Ok);
    }

    private sealed class Handle : IFileOpHandle
    {
        public string OperationId => "private-operation-id";
        internal readonly TaskCompletionSource<FileOpResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<FileOpResult> Completion => Done.Task;
        public void Cancel() => throw new InvalidOperationException("The taskbar cannot cancel operations.");
    }

    [Fact]
    public async Task Operation_publisher_coalesces_buffers_filters_foreign_ops_and_strips_sensitive_fields()
    {
        var path = NewSocketPath();
        var nonce = NewNonce();
        var pal = new ControllablePal();
        await using var server = new ShellCoreServer(pal, pal, pal, new StubSettings(), path, nonce);
        await server.StartAsync(Ct);
        await using var filer = new ShellCoreClient(path, nonce);
        await filer.EnsureConnectedAsync(Ct);
        using var publisher = new FilerActivityPublisher(filer);
        var events = new ConcurrentQueue<CoreEvent>();
        filer.EventReceived += e => { if (e.Operations is { Length: > 0 }) events.Enqueue(e); };
        var handle = new Handle();
        using var stream = new Subject<FileOpProgress>();
        var monitor = publisher.ObserveAsync(100, new CopyRequest
        {
            Timestamp = DateTimeOffset.UtcNow, Sources = [], Destination = new("file", "/private-name")
        }, handle, stream, () => { });
        var progress = new FileOpProgress { OperationId = handle.OperationId, Status = FileOpStatus.Running,
            CurrentFileIndex = 0, TotalFiles = 1, TotalBytes = 20000, BytesTransferred = 0,
            CurrentFileName = "private-name", VolumeKey = "private-disk", Message = "private-message" };
        for (int i = 0; i <= 10000; i++) stream.OnNext(progress with { BytesTransferred = i });
        stream.OnNext(progress with { OperationId = "other", BytesTransferred = 16000 });
        await WaitFor(() => events.Any(e => e.Operations![0].Percent == 50), "coalesced counters");
        handle.Done.SetResult(new FileOpResult { OperationId = handle.OperationId, Kind = FileOpKind.Copy,
            Status = FileOpStatus.PartiallyCompleted, ErrorMessage = "private-failure", ItemResults = [] });
        await monitor;
        await WaitFor(() => events.Any(e => e.Operations![0].Problem), "terminal delivery");
        Assert.InRange(events.Count, 2, 4);
        Assert.All(events, e => Assert.DoesNotContain("private", Encoding.UTF8.GetString(CoreProtocol.Serialize(e))));
    }
}
