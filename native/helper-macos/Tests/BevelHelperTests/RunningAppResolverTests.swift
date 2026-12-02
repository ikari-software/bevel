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
