using Bevel.Core.Vfs;
using Xunit;

namespace Bevel.Core.Tests;

/// <summary>My Computer over made-up drives: slow ones, empty ones and new ones.</summary>
public sealed class DriveScanTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private static async Task<List<IVfsNode>> List(ComputerProvider provider)
    {
        var nodes = new List<IVfsNode>();
        await foreach (var n in provider.EnumerateAsync(VfsPath.Root("computer"), new EnumerateOptions(), default)) nodes.Add(n);
        return nodes;
    }

    [Fact]
    public async Task A_drive_that_does_not_answer_is_listed_without_holding_up_the_rest()
    {
        using var answer = new ManualResetEventSlim();
        var looks = 0;
        var provider = new ComputerProvider(new DriveScan(
            () => [new("/", DriveType.Fixed), new("/Volumes/share", DriveType.Network)],
            d =>
            {
                if (d.Type != DriveType.Network) return new DriveState(d.Type, null, "Disk", 100, 40, "x");
                Interlocked.Increment(ref looks);
                answer.Wait();
                return new DriveState(d.Type, null, "Share", 10, 5, "smb");
            }, Short));
        try
        {
            var first = await List(provider).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["Local Disk", "Network Drive (not responding)"], first.Select(n => n.TypeDescription));
            Assert.Equal([100L, null], first.Select(n => n.Size));

            await List(provider);
            Assert.Equal(1, looks);   // not asked again while the first question is open
        }
        finally { answer.Set(); }

        IVfsNode share = null!;
        for (var i = 0; i < 100 && share?.Size is null; i++) share = (await List(provider))[1];
        Assert.Equal(10, share!.Size);
    }

    [Fact]
    public async Task A_drive_without_a_disc_is_listed_as_such()
    {
        var provider = new ComputerProvider(new DriveScan(
            () => [new("/", DriveType.CDRom)], d => new DriveState(d.Type, "no disc"), Short));

        var drive = Assert.Single(await List(provider));
        Assert.StartsWith("CD Drive (", drive.DisplayName);
        Assert.Equal("CD Drive (no disc)", drive.TypeDescription);
        Assert.Null(drive.Size);
    }

    [Theory]
    [InlineData(DriveType.Fixed, unchecked((int)0x80310000), "locked")]
    [InlineData(DriveType.CDRom, unchecked((int)0x80070015), "no disc")]
    [InlineData(DriveType.Network, unchecked((int)0x80070035), "disconnected")]
    [InlineData(DriveType.Removable, unchecked((int)0x80070015), null)]
    public void Says_why_a_drive_cannot_be_opened(DriveType type, int error, string? expected)
        => Assert.Equal(expected, DriveScan.ProblemOf(type, error));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/Volumes/USB", true)]
    [InlineData("/System/Volumes/VM", false)]
    [InlineData("/dev", false)]
    [InlineData("/Volumes/.timemachine/x", false)]
    public void Mac_system_mounts_are_left_out(string mount, bool shown) => Assert.Equal(shown, DriveScan.IsMacUserMount(mount));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/home", true)]
    [InlineData("/mnt/data", true)]
    [InlineData("/media/me/USB", true)]
    [InlineData("/run/media/me/USB", true)]
    [InlineData("/run/user/1000", false)]
    [InlineData("/proc", false)]
    [InlineData("/boot/efi", false)]
    [InlineData("/snap/core/1", false)]
    public void Linux_system_mounts_are_left_out(string mount, bool shown) => Assert.Equal(shown, DriveScan.IsLinuxUserMount(mount));
}
