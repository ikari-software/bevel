import Darwin

/// Which source answered "which app owns this PID?" for a window in a pass.
enum AppResolutionSource: Equatable {
    /// `NSRunningApplication(processIdentifier:)` — the normal path.
    case lookup
    /// The pass's `NSWorkspace.runningApplications` snapshot — the SAME list app-presence reads.
    case snapshot
    /// The last answer this PID got, trusted only while the process is provably still alive.
    case cache
}

/// Resolves a window's owning app without letting a one-pass LaunchServices glitch read as "quit".
///
/// Observed on device (2026-11-30/12-01, ~40 bursts in a day, also while the machine was idle):
/// for ONE 500 ms pass, `NSRunningApplication(processIdentifier:)` returned nil for the PIDs of apps
/// that had been running for days, while `NSWorkspace.runningApplications` in that same pass still
/// listed them (the app-presence path surfaced them as windowless apps). Every window was dropped as
/// `no-running-app`, broadcast CLOSED, then re-OPENED 600 ms later — the taskbar emptied and refilled.
///
/// The per-PID lookup is one witness, not the truth. Ladder, cheapest and most direct first:
///   1. per-PID lookup;
///   2. the pass snapshot, if `isAlive(pid)` (the list can lag a quit) — so window admission and app presence can no longer contradict each other;
///   3. the cached answer, but only if `isAlive(pid)` AND `sameProcess(cached, pid)` (PID reuse guard).
/// Only when all three fail is the window genuinely ownerless. Generic over the app type so the
/// decision table is tested without a live WindowServer.
enum RunningAppResolver {
    static func resolve<App>(
        pid: pid_t,
        lookup: (pid_t) -> App?,
        snapshot: [pid_t: App],
        cached: App?,
        isAlive: (pid_t) -> Bool,
        sameProcess: (App, pid_t) -> Bool
    ) -> (app: App, source: AppResolutionSource)? {
        if let app = lookup(pid) { return (app, .lookup) }
        if let app = snapshot[pid], isAlive(pid) { return (app, .snapshot) }
        if let app = cached, isAlive(pid), sameProcess(app, pid) { return (app, .cache) }
        return nil
    }

    /// True while a process with this PID exists. EPERM means it exists but isn't ours to signal.
    static func isAlive(_ pid: pid_t) -> Bool {
        guard pid > 0 else { return false }
        return kill(pid, 0) == 0 || errno == EPERM
    }

    /// The executable path of a live PID (nil when it has exited or can't be read). Used to confirm a
    /// cached app still describes the process now holding that PID — PIDs are recycled.
    static func executablePath(of pid: pid_t) -> String? {
        var buf = [CChar](repeating: 0, count: Int(MAXPATHLEN) * 4)
        let n = proc_pidpath(pid, &buf, UInt32(buf.count))
        return n > 0 ? String(cString: buf) : nil
    }
}

/// Per-pass record of owner lookups the per-PID call missed. A reference type so the value-type
/// `SnapshotPass` can carry it through `describe()`; a pass runs on one thread.
final class ResolutionTally {
    var rescued: [(pid: pid_t, name: String, source: AppResolutionSource)] = []
    var lostAlive: [(pid: pid_t, name: String)] = []
}

/// The always-on `[BEVEL-WIN] owner-lookup glitch` report, kept pure so its formatting and dedupe are
/// unit-tested without a live WindowServer. `WindowServiceImpl.reportResolution` only adds the lock
/// and the stderr write.
enum OwnerLookupReport {
    /// The picture a pass saw: one entry per PID (an app may own several windows), in PID order so a
    /// z-order change alone doesn't read as a new picture. `key` is "" when nothing needed a fallback.
    static func picture(_ tally: ResolutionTally) -> (key: String, apps: Int) {
        let rescued = uniqueByPID(tally.rescued, pid: \.pid).map { "\($0.name)/\($0.pid)(\($0.source))" }
        let lost = uniqueByPID(tally.lostAlive, pid: \.pid).map { "\($0.name)/\($0.pid)" }
        guard !rescued.isEmpty || !lost.isEmpty else { return ("", 0) }
        let key = "kept=[\(rescued.joined(separator: ", "))] LOST-while-cached=[\(lost.joined(separator: ", "))]"
        return (key, rescued.count + lost.count)
    }

    /// Whether to write this pass's picture, and the dedupe state afterwards. A PID that misses EVERY
    /// pass would otherwise repeat at 2 Hz, so a picture is written once until it changes. Only a
    /// clean reconcile re-arms it: ListWindows/Changes-snapshot passes interleave with the poll and
    /// must not reset what the poll is suppressing.
    static func decide(key: String, last: String, forReconcile: Bool) -> (write: Bool, last: String) {
        if key.isEmpty { return (false, forReconcile ? "" : last) }
        if key == last { return (false, last) }
        return (true, key)
    }

    static func line(_ picture: (key: String, apps: Int), runningApplications: Int) -> String {
        "[BEVEL-WIN] owner-lookup glitch: per-pid lookup missed \(picture.apps) app(s); "
            + "runningApplications=\(runningApplications); \(picture.key)\n"
    }

    private static func uniqueByPID<T>(_ items: [T], pid: KeyPath<T, pid_t>) -> [T] {
        var seen = Set<pid_t>()
        return items.filter { seen.insert($0[keyPath: pid]).inserted }.sorted { $0[keyPath: pid] < $1[keyPath: pid] }
    }
}
