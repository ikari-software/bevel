using Bevel.Core.Vfs;
using Xunit;

namespace Bevel.Core.Tests;

public sealed class PollingWatcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-poll-{Guid.NewGuid():N}");
    private readonly string _folder;

    public PollingWatcherTests() => Directory.CreateDirectory(_folder = Path.Combine(_dir, "parent", "folder"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Counter : IObserver<FsChangeBatch>
    {
        public readonly SemaphoreSlim Seen = new(0);
        public void OnNext(FsChangeBatch value) => Seen.Release();
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    [Fact]
    public async Task Notices_changes_and_the_folder_going_and_coming_back()
    {
        var seen = new Counter();
        using var watcher = new PollingWatcher(() => PollingWatcher.OfFolder(_folder), TimeSpan.FromMilliseconds(20));
        using var _ = watcher.Changes.Subscribe(seen);
        async Task Expect(Action change)
        {
            change();
            Assert.True(await seen.Seen.WaitAsync(TimeSpan.FromSeconds(10)));
            await Task.Delay(100);
            while (seen.Seen.Wait(0)) { }   // creating and filling a file may be seen as two changes
        }

        var file = Path.Combine(_folder, "a.txt");
        await Expect(() => File.WriteAllText(file, "x"));
        await Expect(() => File.WriteAllText(file, "longer"));
        await Expect(() => File.Move(file, Path.Combine(_folder, "b.txt")));
        await Expect(() => Directory.Delete(_folder, true));
        await Expect(() => Directory.CreateDirectory(_folder));
    }

    /// <summary>A FileSystemWatcher on the folder makes this fail with "access denied" on Windows.</summary>
    [Fact]
    public void A_watched_folder_does_not_block_renaming_the_one_above()
    {
        using var watcher = new LocalFsProvider().CreateWatcher(new VfsPath("file", _folder));
        Assert.NotNull(watcher);
        Directory.Move(Path.Combine(_dir, "parent"), Path.Combine(_dir, "renamed"));
        Assert.True(Directory.Exists(Path.Combine(_dir, "renamed", "folder")));
    }

    [Theory]
    [InlineData(1, 1000)]
    [InlineData(100, 5000)]
    [InlineData(60_000, 30_000)]
    public void A_slow_folder_is_checked_less_often(int cost, int pause)
        => Assert.Equal(pause, PollingWatcher.Pause(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(cost)).TotalMilliseconds);
}
