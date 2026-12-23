using System.Runtime.CompilerServices;
using Bevel.Pal.Abstractions;

namespace Bevel.Core.Vfs;

/// <summary>
/// VFS provider for the "My Computer" namespace root.
/// Scheme = "computer". Roots at the Desktop/My Computer level.
/// Enumerates mounted volumes/drives as child nodes.
/// </summary>
public sealed class ComputerProvider : IVfsProvider
{
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(500);

    private readonly DriveScan _drives;

    /// <param name="labels">Platform lookup for real volume labels ("Macintosh HD") —
    /// bevel-1cc. Null (tests, platforms without one) renders mount-path-derived names.</param>
    public ComputerProvider(IVolumeLabelSource? labels = null)
        : this(new DriveScan(DriveScan.System, d => DriveScan.LookAt(d, labels is null ? null : labels.LabelFor), Patience)) { }

    internal ComputerProvider(DriveScan drives) => _drives = drives;

    public string Scheme => "computer";

    public async ValueTask<IVfsNode> ResolveAsync(VfsPath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (path.IsRoot)
        {
            return VirtualNode.VirtualRoot(path, "My Computer", IconKey.Computer());
        }

        // Resolve a volume by its mount identity — the path segment is the ESCAPED mount path,
        // never the display name (which embeds '/' on macOS, e.g. "Macintosh HD (/)", and would
        // be mangled by VfsPath's separator handling — bevel-d3b).
        var mount = MountPathFor(path);
        var found = await _drives.ReadAsync(d => d.Mount == mount, recheckNetwork: true, ct).ConfigureAwait(false);
        return found is [var (drive, state)]
            ? CreateVolumeNode(path, drive, state)
            : throw new DirectoryNotFoundException($"Volume not found: {mount}");
    }

    public async IAsyncEnumerable<IVfsNode> EnumerateAsync(
        VfsPath folder,
        EnumerateOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!folder.IsRoot)
        {
            // A specific volume — enumerate its root directory via file provider
            yield break; // Volumes enumerate their root via the file scheme, not here
        }

        foreach (var (drive, state) in await _drives.ReadAsync(d => DriveScan.IsUserMount(d.Mount), recheckNetwork: true, ct).ConfigureAwait(false))
            yield return CreateVolumeNode(VfsPath.Combine(folder, VolumeKeyFor(drive)), drive, state);
    }

    public ValueTask<Stream> OpenReadAsync(VfsPath file, CancellationToken ct)
        => throw new NotSupportedException("Computer namespace does not support file reads.");

    public ValueTask<IVfsMutator?> GetMutatorAsync(VfsPath folder, CancellationToken ct)
        => ValueTask.FromResult<IVfsMutator?>(null);

    public IDirectoryWatcher? CreateWatcher(VfsPath folder)
        => folder.IsRoot ? new PollingWatcher(Fingerprint, TimeSpan.FromSeconds(3)) : null;

    // Free space is left out: it changes all the time.
    private long Fingerprint() => _drives.ReadAsync(d => DriveScan.IsUserMount(d.Mount), recheckNetwork: false, CancellationToken.None)
        .GetAwaiter().GetResult()
        .Aggregate(0L, (sum, d) => HashCode.Combine(sum, d.Drive.Mount, d.State with { Free = 0 }));

    public NameValidationResult ValidateName(VfsPath folder, string proposedName)
        => NameValidationResult.Fail("Cannot rename items in Computer.");

    /// <summary>
    /// Translates a volume node to the native mount path it stands for (e.g. the
    /// "Local Disk (C:)" node → "C:\"), so the shell can navigate into it via the file provider
    /// without reaching into ExtraColumns. The root ("My Computer") and unmatched/absent volumes
    /// have no effective path.
    /// </summary>
    public string? ResolveEffectivePath(VfsPath path)
    {
        if (path.IsRoot) return null;
        var mount = MountPathFor(path);
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { return null; }
        return drives.FirstOrDefault(d => d.RootDirectory.FullName == mount)?.RootDirectory.FullName;
    }

    /// <summary>bevel-cq7g: a volume node navigates to its native file:// mount (the same target
    /// <see cref="ResolveEffectivePath"/> reports); the computer root and unmatched volumes return
    /// null and stay put.</summary>
    public VfsPath? ResolveNavigationTarget(VfsPath path)
    {
        var mount = ResolveEffectivePath(path);
        return mount is null ? null : new VfsPath("file", mount);
    }

    /// <summary>
    /// The path segment for a volume: its native mount path, percent-escaped so the segment
    /// contains no '/' or '\' (VfsPath splits segments on separators; bevel-d3b). This is the
    /// volume's IDENTITY — stable across label changes and collision-free — while
    /// the display name is presentation only and never appears in paths.
    /// </summary>
    private static string VolumeKeyFor(DriveEntry drive) => Uri.EscapeDataString(drive.Mount);

    /// <summary>Inverse of <see cref="VolumeKeyFor"/>: the native mount path a volume path segment stands for.</summary>
    private static string MountPathFor(VfsPath path) => Uri.UnescapeDataString(path.FileName);

    private static IVfsNode CreateVolumeNode(VfsPath path, DriveEntry drive, DriveState state)
    {
        var (icon, type) = state.Type switch
        {
            DriveType.Fixed => (IconKey.FixedDrive(), "Local Disk"),
            DriveType.CDRom => (IconKey.CdDrive(), "CD Drive"),
            DriveType.Network => (IconKey.NetDrive(), "Network Drive"),
            DriveType.Removable => (IconKey.RemovableDrive(), "Removable Disk"),
            _ => (IconKey.FixedDrive(), "Drive"),
        };

        // Win2000 presentation: "Label (mount)". Trimming the POSIX root "/" would leave an
        // empty mount, so keep the name verbatim then.
        var mount = drive.Mount.TrimEnd(Path.DirectorySeparatorChar);
        if (mount.Length == 0) mount = drive.Mount;
        var label = state.Label ?? (state.Problem is null ? null : type);

        return new VirtualNode
        {
            Path = path,
            DisplayName = label is null ? mount : $"{label} ({mount})",
            Kind = VfsNodeKind.Volume,
            MightHaveChildren = true,
            Size = state.Problem is null ? state.Total : null,
            Modified = null,
            TypeDescription = state.Problem is null ? type : $"{type} ({state.Problem})",
            IconKey = icon,
            Caps = VfsCapabilities.Properties,
            Volume = new VolumeInfo(drive.Mount, state.Total, state.Free, state.Format),
        };
    }
}
