import CoreGraphics

/// Windows the AX-event fast path announced that the 500 ms snapshot never confirmed (bevel-bg5o).
///
/// The fast path (`enqueueAXEvent` / the app-activation focus hook) builds a window straight from AX
/// when it is not in `windowStore` and broadcasts it at once, so a new window gets its button
/// instantly. But `reconcile()` only sends CLOSED for ids that were in `windowStore`, so a window the
/// fast path announced and the snapshot then REJECTED (any `describe()` gate the fast path does not
/// mirror — the "two paths drift" class, which has recurred each time a gate was added to only one
/// side) or that closed before a pass ever saw it, never got a CLOSED. The taskbar's 2 s backstop
/// could hide that, until it too stopped; the result was a permanent ghost button.
///
/// Instead of mirroring one more gate, the snapshot now takes back whatever it does not confirm,
/// whichever gate disagreed. Each announcement records the pass generation it happened in; a pass
/// only takes back announcements made BEFORE it began, so a window that opens mid-pass (and is simply
/// not in that pass's CG list yet) is not closed and reopened.
struct FastPathLedger {
    private(set) var announced: [CGWindowID: UInt64] = [:]

    /// Record a fast-path announcement made while `generation` was the latest pass to have begun.
    mutating func note(_ id: CGWindowID, generation: UInt64) {
        if announced[id] == nil { announced[id] = generation }
    }

    /// Settle the ledger after the pass that began as `passGeneration` kept `kept`. Returns the ids to
    /// broadcast CLOSED for: announced before this pass began and not kept. Kept ids are now tracked by
    /// the store (its own diff closes them later), so they are forgotten too. Ids announced during this
    /// pass and not yet kept wait for the next one.
    mutating func settle(kept: Set<CGWindowID>, passGeneration: UInt64) -> [CGWindowID] {
        var takeBack: [CGWindowID] = []
        for (id, gen) in announced {
            if kept.contains(id) {
                announced[id] = nil
            } else if gen < passGeneration {
                takeBack.append(id)
                announced[id] = nil
            }
        }
        return takeBack.sorted()
    }
}
