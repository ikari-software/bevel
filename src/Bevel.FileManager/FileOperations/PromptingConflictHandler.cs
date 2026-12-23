using Bevel.Core.Vfs;

namespace Bevel.FileManager.FileOperations;

/// <summary>What the "Confirm File Replace" dialog shows about a clash.</summary>
public sealed record FileConflict(
    VfsPath Source, VfsPath Destination, long? SourceSize, long? DestSize,
    DateTimeOffset? SourceModified, DateTimeOffset? DestModified);

/// <summary>Asks the user about each clash through <paramref name="ask"/>, which must marshal to the UI
/// thread itself: the engine calls from pool threads.</summary>
public sealed class PromptingConflictHandler(
    Func<FileConflict, CancellationToken, Task<ConflictResolution>> ask) : IConflictHandler
{
    public bool AsksUser => true;

    public ValueTask<ConflictResolution> ResolveConflictAsync(
        VfsPath source, VfsPath destination, long? sourceSize, long? destSize,
        DateTimeOffset? sourceModified, DateTimeOffset? destModified, ConflictScope scope,
        CancellationToken ct)
        => new(ask(new FileConflict(source, destination, sourceSize, destSize, sourceModified, destModified), ct));
}
