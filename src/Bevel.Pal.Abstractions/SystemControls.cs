namespace Bevel.Pal.Abstractions;

/// <summary>DeviceKey is opaque and session-only. An absent value means the provider cannot verify
/// that capability. Never infer a control is writable just because it has a readable value.</summary>
public sealed record AudioOutput(string DeviceKey, string Label, int? Volume, bool? Muted,
    bool CanAdjust = false, bool CanMute = false);

public sealed record SystemStatus(AudioOutput? Output = null, bool? NetworkAvailable = null,
    string? Power = null, string? Input = null);

public interface ISystemControls
{
    Task<SystemStatus> ReadAsync(CancellationToken ct);
    Task<AudioOutput?> SetOutputAsync(string expectedDevice, int? volume, bool? mute, CancellationToken ct);
}
