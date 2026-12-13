import XCTest
@testable import BevelHelper

/// `FastPathLedger` (bevel-bg5o): a window the AX fast path announced must be confirmed by the
/// snapshot or taken back — never left as a permanent taskbar button.
final class FastPathLedgerTests: XCTestCase {
    func testAnnouncedButNotKeptIsTakenBackByTheNextPass() {
        var ledger = FastPathLedger()
        ledger.note(42, generation: 1)                     // announced after pass 1 began
        XCTAssertEqual(ledger.settle(kept: [], passGeneration: 2), [42],
                       "a window the snapshot rejected (or that closed between polls) must get a CLOSED")
        XCTAssertTrue(ledger.announced.isEmpty, "taken back once, not every pass")
        XCTAssertEqual(ledger.settle(kept: [], passGeneration: 3), [])
    }

    func testKeptWindowIsHandedToTheStoreNotTakenBack() {
        var ledger = FastPathLedger()
        ledger.note(7, generation: 1)
        XCTAssertEqual(ledger.settle(kept: [7], passGeneration: 2), [])
        XCTAssertTrue(ledger.announced.isEmpty, "the store's own diff closes it from now on")
    }

    /// A window that opens DURING a pass is not in that pass's CG list yet. Taking it back would flash
    /// the button closed and reopen it 500 ms later; it waits for the next pass instead.
    func testAnnouncementDuringThePassWaitsForTheNextOne() {
        var ledger = FastPathLedger()
        ledger.note(9, generation: 5)                      // pass 5 is the one now running
        XCTAssertEqual(ledger.settle(kept: [], passGeneration: 5), [])
        XCTAssertEqual(ledger.settle(kept: [9], passGeneration: 6), [], "the next pass confirmed it")
        XCTAssertTrue(ledger.announced.isEmpty)
    }

    func testRepeatAnnouncementsKeepTheEarliestGeneration() {
        var ledger = FastPathLedger()
        ledger.note(3, generation: 1)
        ledger.note(3, generation: 4)                      // focus/title events for the same window
        XCTAssertEqual(ledger.settle(kept: [], passGeneration: 4), [3],
                       "re-announcing must not keep postponing the take-back")
    }

    func testTakeBackOrderIsStable() {
        var ledger = FastPathLedger()
        for id: CGWindowID in [30, 10, 20] { ledger.note(id, generation: 1) }
        XCTAssertEqual(ledger.settle(kept: [20], passGeneration: 2), [10, 30])
    }
}
