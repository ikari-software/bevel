import XCTest
@testable import BevelHelper

/// Decision table for `RunningAppResolver` — the guard against a one-pass LaunchServices glitch
/// (per-PID `NSRunningApplication` lookup returning nil for long-running apps) emptying the taskbar.
final class RunningAppResolverTests: XCTestCase {
    private struct App: Equatable { let name: String; let exe: String }
    private let zen = App(name: "Zen", exe: "/Applications/Zen.app/Contents/MacOS/zen")

    private func resolve(
        lookup: App? = nil, snapshot: [pid_t: App] = [:], cached: App? = nil,
        alive: Bool = true, exeNow: String? = "/Applications/Zen.app/Contents/MacOS/zen"
    ) -> (app: App, source: AppResolutionSource)? {
        RunningAppResolver.resolve(
            pid: 4691,
            lookup: { _ in lookup },
            snapshot: snapshot,
            cached: cached,
            isAlive: { _ in alive },
            sameProcess: { app, _ in app.exe == exeNow })
    }

    func testPerPidLookupWinsWhenItAnswers() {
        let other = App(name: "Other", exe: "/x")
        let r = resolve(lookup: zen, snapshot: [4691: other], cached: other)
        XCTAssertEqual(r?.app, zen)
        XCTAssertEqual(r?.source, .lookup)
    }

    /// The observed glitch: lookup nil, but runningApplications in the same pass still lists the app.
    func testLookupMissFallsBackToThePassSnapshot() {
        let r = resolve(lookup: nil, snapshot: [4691: zen])
        XCTAssertEqual(r?.app, zen)
        XCTAssertEqual(r?.source, .snapshot)
    }

    func testStaleSnapshotDoesNotKeepAnExitedProcess() {
        XCTAssertNil(resolve(lookup: nil, snapshot: [4691: zen], alive: false))
    }

    func testBothMissButProcessAliveAndSameExecutableUsesCache() {
        let r = resolve(lookup: nil, snapshot: [:], cached: zen, alive: true)
        XCTAssertEqual(r?.app, zen)
        XCTAssertEqual(r?.source, .cache)
    }

    func testCacheIsNotTrustedOnceTheProcessHasExited() {
        XCTAssertNil(resolve(lookup: nil, snapshot: [:], cached: zen, alive: false),
                     "a genuinely quit app must still drop its windows")
    }

    func testCacheIsNotTrustedWhenThePidWasRecycledByAnotherExecutable() {
        XCTAssertNil(resolve(lookup: nil, snapshot: [:], cached: zen, alive: true, exeNow: "/usr/bin/other"))
        XCTAssertNil(resolve(lookup: nil, snapshot: [:], cached: zen, alive: true, exeNow: nil))
    }

    func testNothingKnownMeansOwnerless() {
        XCTAssertNil(resolve(lookup: nil, snapshot: [:], cached: nil))
    }

    func testLivenessAndExecutablePathAgainstRealProcesses() {
        let me = getpid()
        XCTAssertTrue(RunningAppResolver.isAlive(me))
        XCTAssertTrue(RunningAppResolver.isAlive(1), "launchd exists; EPERM must still count as alive")
        XCTAssertFalse(RunningAppResolver.isAlive(0))
        XCTAssertFalse(RunningAppResolver.isAlive(-1))
        let path = RunningAppResolver.executablePath(of: me)
        XCTAssertEqual(path.map { URL(fileURLWithPath: $0).lastPathComponent },
                       URL(fileURLWithPath: CommandLine.arguments[0]).lastPathComponent,
                       "proc_pidpath must name this test process's own executable")
    }
}

/// `OwnerLookupReport`: what the always-on glitch line says, and when it is written. The dedupe is
/// what keeps a PID that misses every pass from writing at 2 Hz.
final class OwnerLookupReportTests: XCTestCase {
    private func tally(rescued: [(pid_t, String, AppResolutionSource)] = [], lost: [(pid_t, String)] = []) -> ResolutionTally {
        let t = ResolutionTally()
        t.rescued = rescued.map { (pid: $0.0, name: $0.1, source: $0.2) }
        t.lostAlive = lost.map { (pid: $0.0, name: $0.1) }
        return t
    }

    func testCleanPassHasEmptyPicture() {
        let p = OwnerLookupReport.picture(tally())
        XCTAssertEqual(p.key, "")
        XCTAssertEqual(p.apps, 0)
    }

    /// An app owns several windows: one entry per PID, in PID order, so z-order alone never changes it.
    func testPictureIsOnePerPIDInPIDOrder() {
        let a = OwnerLookupReport.picture(tally(
            rescued: [(156, "Zen", .snapshot), (70, "TM", .cache), (156, "Zen", .snapshot)],
            lost: [(9, "Gone"), (9, "Gone")]))
        XCTAssertEqual(a.key, "kept=[TM/70(cache), Zen/156(snapshot)] LOST-while-cached=[Gone/9]")
        XCTAssertEqual(a.apps, 3)
        let reordered = OwnerLookupReport.picture(tally(rescued: [(70, "TM", .cache), (156, "Zen", .snapshot)], lost: [(9, "Gone")]))
        XCTAssertEqual(reordered.key, a.key)
    }

    func testLineCarriesCountsAndPicture() {
        let p = OwnerLookupReport.picture(tally(rescued: [(156, "Zen", .snapshot)]))
        XCTAssertEqual(OwnerLookupReport.line(p, runningApplications: 225),
                       "[BEVEL-WIN] owner-lookup glitch: per-pid lookup missed 1 app(s); runningApplications=225; kept=[Zen/156(snapshot)] LOST-while-cached=[]\n")
    }

    func testNewPictureIsWrittenAndRepeatIsSuppressed() {
        let first = OwnerLookupReport.decide(key: "k1", last: "", forReconcile: true)
        XCTAssertTrue(first.write)
        XCTAssertEqual(first.last, "k1")
        XCTAssertFalse(OwnerLookupReport.decide(key: "k1", last: first.last, forReconcile: true).write)
        XCTAssertFalse(OwnerLookupReport.decide(key: "k1", last: first.last, forReconcile: false).write)
        XCTAssertTrue(OwnerLookupReport.decide(key: "k2", last: first.last, forReconcile: false).write)
    }

    /// Only a clean RECONCILE re-arms: an interleaved clean ListWindows pass must not, or the poll's
    /// still-ongoing glitch would be written again on its next pass.
    func testOnlyACleanReconcileReArms() {
        let viaList = OwnerLookupReport.decide(key: "", last: "k1", forReconcile: false)
        XCTAssertFalse(viaList.write)
        XCTAssertEqual(viaList.last, "k1")
        XCTAssertFalse(OwnerLookupReport.decide(key: "k1", last: viaList.last, forReconcile: true).write)

        let viaPoll = OwnerLookupReport.decide(key: "", last: "k1", forReconcile: true)
        XCTAssertFalse(viaPoll.write)
        XCTAssertEqual(viaPoll.last, "")
        XCTAssertTrue(OwnerLookupReport.decide(key: "k1", last: viaPoll.last, forReconcile: true).write)
    }
}
