using Bevel.App;
using Bevel.App.Supervision;
using Bevel.ShellCore.Ipc;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The SpawnFiler launcher verb (bevel-t48y Task 2): payload codec, a live round-trip through the UDS
/// control transport, and the <see cref="LauncherFilerSpawner"/> routing — supervised opens go to the
/// launcher; unsupervised or unreachable launcher falls back to the in-process spawner, so an open
/// never silently dies. Verbs 1–6 stay byte-identical (one byte in, one ack byte out).
/// </summary>
public sealed class LauncherControlTests : IDisposable
{

    private readonly string _socketPath;
    private readonly byte[] _nonce;

    public LauncherControlTests()
    {
        // Short stem: macOS sun_path is 104 bytes.
        _socketPath = Path.Combine(Path.GetTempPath(), $"bvllc-{Guid.NewGuid():N}"[..12] + ".sock");
        _nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        Environment.SetEnvironmentVariable(LauncherControl.SocketEnv, _socketPath);
        Environment.SetEnvironmentVariable(LauncherControl.TokenEnv, Convert.ToHexString(_nonce));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(LauncherControl.SocketEnv, null);
        Environment.SetEnvironmentVariable(LauncherControl.TokenEnv, null);
    }

    // ── Payload codec ────────────────────────────────────────────────────

    [Theory]
    [InlineData("/Users/ikari/Documents", false, null)]
    [InlineData("/", true, null)]
    [InlineData("/tmp/ünïcode path", false, "/tmp/ünïcode path/a-file.txt")]
    [InlineData("/work", false, null, Bevel.Interop.ViewMode.Details)]
    [InlineData("/work", false, "/work/a", Bevel.Interop.ViewMode.List)]
    public void SpawnFiler_payload_round_trips(string openPath, bool search, string? selectPath, Bevel.Interop.ViewMode? view = null)
    {
        var payload = LauncherControl.EncodeSpawnFiler(openPath, search, selectPath, view);
        Assert.Equal((byte)LauncherControl.Command.SpawnFiler, payload[0]);

        var decoded = LauncherControl.DecodeSpawnFiler(payload);
        Assert.NotNull(decoded);
        Assert.Equal(openPath, decoded!.Value.OpenPath);
        Assert.Equal(search, decoded.Value.Search);
        Assert.Equal(selectPath, decoded.Value.SelectPath);
        Assert.Equal(view, decoded.Value.View);
    }

    [Fact]
    public async Task Opening_with_a_view_hands_it_to_the_new_filer()
    {
        var spawner = new TestFilerSpawner();
        await new SpawningShellSurface(spawner).OpenAsync(new("file", "/work"), Bevel.Interop.ViewMode.Details, default);
        Assert.Equal(Bevel.Interop.ViewMode.Details, spawner.View);
        Assert.Contains("--view=Details", Program.BuildFilerArgs(["--view=List"], "/work", view: spawner.View));
        Assert.DoesNotContain("--view=List", Program.BuildFilerArgs(["--view=List"], "/work", view: spawner.View));
    }

    [Fact]
    public void SpawnFiler_decode_rejects_malformed_payloads()
    {
        Assert.Null(LauncherControl.DecodeSpawnFiler(Array.Empty<byte>()));
        Assert.Null(LauncherControl.DecodeSpawnFiler(new byte[] { (byte)LauncherControl.Command.Quit, 0, (byte)'x' }));
        Assert.Null(LauncherControl.DecodeSpawnFiler(new byte[] { (byte)LauncherControl.Command.SpawnFiler, 2, 0x41 })); // has-select but no NUL
        Assert.Null(LauncherControl.DecodeSpawnFiler(new byte[] { (byte)LauncherControl.Command.SpawnFiler, 0 }));     // no path at all
    }

    [Fact]
    public void ApplyUpdate_payload_round_trips()
    {
        const string feed = "https://github.com/ikari-software/bevel";
        var payload = LauncherControl.EncodeApplyUpdate(feed);
        Assert.Equal((byte)LauncherControl.Command.ApplyUpdate, payload[0]);
        Assert.Equal(feed, LauncherControl.DecodeApplyUpdate(payload));
    }

    [Fact]
    public void ApplyUpdate_decode_rejects_other_verbs_and_empty_payloads()
    {
        Assert.Null(LauncherControl.DecodeApplyUpdate(Array.Empty<byte>()));
        Assert.Null(LauncherControl.DecodeApplyUpdate(new byte[] { (byte)LauncherControl.Command.ApplyUpdate }));
        Assert.Null(LauncherControl.DecodeApplyUpdate(new byte[] { (byte)LauncherControl.Command.Quit, (byte)'x' }));
    }

    // ── Live round-trip ─────────────────────────────────────────────────

    [Fact]
    public async Task TrySpawnFiler_round_trips_through_the_launcher_transport()
    {
        byte[]? seen = null;
        await using var server = new UdsMessageServer(_socketPath, _nonce,
            (_, payload, _) =>
            {
                seen = payload.ToArray();
                return ValueTask.FromResult(new byte[] { 1 });
            });
        server.Start();

        Assert.True(LauncherControl.TrySpawnFiler("/tmp/target", search: true, selectPath: "/tmp/target/one.txt"));
        var decoded = Assert.NotNull(LauncherControl.DecodeSpawnFiler(seen));
        Assert.Equal("/tmp/target", decoded.OpenPath);
        Assert.True(decoded.Search);
        Assert.Equal("/tmp/target/one.txt", decoded.SelectPath);
    }

    [Fact]
    public async Task TrySpawnFiler_reads_a_NACK_as_false()
    {
        await using var server = new UdsMessageServer(_socketPath, _nonce,
            (_, _, _) => ValueTask.FromResult(new byte[] { 0 }));
        server.Start();
        Assert.False(LauncherControl.TrySpawnFiler("/tmp/x"));
    }

    // ── LauncherFilerSpawner routing ─────────────────────────────────────


    [Fact]
    public async Task Supervised_spawn_with_ack_does_not_fall_back()
    {
        var fallback = new TestFilerSpawner();
        await using var server = new UdsMessageServer(_socketPath, _nonce,
            (_, _, _) => ValueTask.FromResult(new byte[] { 1 }));
        server.Start();

        new LauncherFilerSpawner(fallback).Spawn("/tmp/a", selectPath: "/tmp/a/b", search: true);

        Assert.Empty(fallback.Calls);   // the launcher owned the open
    }

    [Fact]
    public void Unreachable_or_unsupervised_launcher_falls_back_in_process()
    {
        // Supervised but nothing listening at the socket → fallback (no launcher is the next case).
        var fallback = new TestFilerSpawner();
        new LauncherFilerSpawner(fallback).Spawn("/tmp/a");
        Assert.Single(fallback.Calls);

        // Unsupervised entirely (env cleared) → fallback.
        Environment.SetEnvironmentVariable(LauncherControl.SocketEnv, null);
        Environment.SetEnvironmentVariable(LauncherControl.TokenEnv, null);
        fallback.Calls.Clear();
        new LauncherFilerSpawner(fallback).Spawn("/tmp/b", search: true);
        Assert.Equal(("/tmp/b", (string?)null, true), fallback.Calls.Single());
    }
}
