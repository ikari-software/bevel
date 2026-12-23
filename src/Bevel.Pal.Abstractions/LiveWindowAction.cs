namespace Bevel.Pal.Abstractions;

/// <summary>A short-lived gesture or reversible batch must never enter a reconnect replay queue.</summary>
public enum LiveWindowAction { Minimize, Restore, RestoreAndActivate, Activate, Reposition, Close }

/// <summary>Only facts required to validate the action cross the bridge. No titles or icon pixels.</summary>
public sealed record LiveWindowRequest(
    ForeignWindowId Id, int Pid, string? BundleId, bool WasMinimized, LiveWindowAction Action,
    PalRect? Bounds = null, PalRect? ExpectedBounds = null, bool PreserveFocus = false,
    bool WasOnOtherSpace = false, bool WasFullscreen = false)
{
    public bool Matches(ForeignWindow w) =>
        w.Id == Id && w.Pid == Pid && w.BundleId == BundleId &&
        (Pid > 0 || !string.IsNullOrEmpty(BundleId)) &&
        w.IsMinimized == WasMinimized && !w.IsAppPresence && w.IsFullscreen == WasFullscreen &&
        w.IsOnOtherSpace == WasOnOtherSpace &&
        (Action is LiveWindowAction.Activate or LiveWindowAction.RestoreAndActivate or LiveWindowAction.Close ||
            !WasFullscreen && !WasOnOtherSpace) &&
        (Action != LiveWindowAction.Reposition || (Bounds is { Width: > 0, Height: > 0 } &&
            ExpectedBounds is { } source && FrameGuard.Matches(w.Bounds, source)));
}
