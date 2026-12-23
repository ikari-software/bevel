import AppKit
import ApplicationServices
import CoreGraphics
import Foundation
import GRPCCore
import GRPCProtobuf
import ScreenCaptureKit

// MARK: - Private API declarations

/// Private SPI: map an AXUIElement to its CGWindowID.
/// Returns `kAXErrorSuccess` (0) when the mapping succeeds.
@_silgen_name("_AXUIElementGetWindow")
func _AXUIElementGetWindow(_ element: AXUIElement, _ windowId: inout CGWindowID) -> AXError

/// Private SPI: reduce AX messaging timeout to avoid hangs on unresponsive apps.
/// Default is often 6s; we cap at ~1s per the spec (R18).
@_silgen_name("AXUIElementSetMessagingTimeout")
func _AXUIElementSetMessagingTimeout(_ element: AXUIElement, _ timeoutInSeconds: Float) -> AXError

// MARK: - AXObserver C callback

/// Global C callback invoked by the AXObserver run loop.
/// Bridges back to the WindowServiceImpl via the `refcon` pointer.
private func axObserverCallback(
    observer: AXObserver,
    element: AXUIElement,
    notification: CFString,
    refcon: UnsafeMutableRawPointer?
) {
    guard let refcon else { return }
    let svc = Unmanaged<WindowServiceImpl>.fromOpaque(refcon).takeUnretainedValue()
    if notification as String == kAXWindowCreatedNotification {
        observeWindow(element, observer: observer, refcon: refcon)
    }
    svc.enqueueAXEvent(observer: observer, element: element, notification: notification)
}

/// Ask for the notifications that exist per window, not per app.
private func observeWindow(_ window: AXUIElement, observer: AXObserver, refcon: UnsafeMutableRawPointer) {
    for notif in [
        kAXTitleChangedNotification,
        kAXWindowMiniaturizedNotification,
        kAXWindowDeminiaturizedNotification,
        kAXMovedNotification,
        kAXResizedNotification,
    ] {
        AXObserverAddNotification(observer, window, notif as CFString, refcon)
    }
}

// MARK: - AXNotification → WindowChange.Kind helper

func axNotificationToChangeKind(_ notification: String) -> Bevel_Helper_V1_WindowChange.Kind? {
    switch notification {
    case kAXFocusedWindowChangedNotification: return .focused
    case kAXTitleChangedNotification:         return .titleChanged
    case kAXWindowMiniaturizedNotification:   return .minimized
    case kAXWindowDeminiaturizedNotification: return .deminimized
    case kAXMovedNotification:                return .moved
    case kAXResizedNotification:              return .moved
    case kAXWindowCreatedNotification:        return .opened
    case kAXUIElementDestroyedNotification:   return .closed
    default: return nil
    }
}

// MARK: - Geometry sanitizer

/// Clamp a foreign-process-supplied CGFloat to Int32. A plain `Int32(...)` cast TRAPS on NaN,
/// infinity, or out-of-range values — and window geometry here comes from other apps' AX servers
/// and CGWindowList entries, so one hostile/buggy app reporting absurd geometry would crash-loop
/// the helper (review: adversarial, validated).
private func clampToInt32(_ v: CGFloat) -> Int32 {
    v.isFinite ? Int32(clamping: Int64(v.rounded())) : 0
}

// MARK: - WindowServiceImpl

/// Window enumeration and control service backed by CGWindowList + AXUIElement.
///
/// Implements the `WindowService` gRPC contract:
/// - `ListWindows`     — enumerate all on-screen layer-0 windows
/// - `Activate`        — bring a window to the foreground
/// - `Minimize`        — minimize a window into the Dock
/// - `Restore`         — restore a minimized window
/// - `Close`           — close a window
/// - `Zoom`            — green-button zoom via an AXZoomButton press (bevel-kpkx)
/// - `ListSpaces` / `MoveWindowToSpace` — Mission Control Spaces via private SkyLight only (bevel-44vg SPIKE)
/// - `Changes`         — snapshot-then-deltas stream (server-streaming)
///
/// Correlation between CGWindowIDs and AXUIElements uses the private
/// `_AXUIElementGetWindow` SPI with a frame-comparison fallback.
/// AXObserver notifications drive the change stream, backstopped by a
/// mandatory ≥1s reconciliation poll (AX notifications are unreliable).
final class WindowServiceImpl: RegistrableRPCService, @unchecked Sendable {
    let expectedKey: String

    /// The shell process (Bevel.App) that launched this helper. Its own windows
    /// (desktop, taskbar, file manager) must be excluded from enumeration — the
    /// helper runs in a SEPARATE process, so `getpid()` only excludes the helper,
    /// not the shell whose windows we'd otherwise mirror back onto its own taskbar.
    let parentPID: pid_t

    /// Last observed frontmost application that is not the shell itself.
    /// Read and written from both the reconciliation poll and gRPC handler
    /// threads, so every access MUST hold `stateLock`.
    private var lastForeignFrontmostPID: pid_t?

    // MARK: - State

    /// Current window snapshot keyed by CGWindowID, updated by reconciliation poll.
    private let stateLock = NSLock()
    /// Off-screen + AX-less windows: live (other Space / AX-less app) vs closed-window tombstone.
    let offscreenTracker = OffscreenWindowTracker()   // internal for @testable unit coverage
    private var windowStore: [CGWindowID: Bevel_Helper_V1_TaskbarWindow] = [:]
    /// Fast-path announcements the snapshot has yet to confirm, and the generation of the latest
    /// reconcile pass to begin (both under `stateLock`; see `FastPathLedger`, bevel-bg5o).
    private var fastPathLedger = FastPathLedger()
    private var passGeneration: UInt64 = 0

    /// Last successfully resolved Dock app per window-owning PID — the third rung of
    /// `RunningAppResolver`, so a one-pass LaunchServices glitch can't read as "the app quit".
    /// Pruned each reconcile to the PIDs CG still lists. Guarded by `stateLock`.
    private var resolvedAppCache: [pid_t: NSRunningApplication] = [:]

    /// Last non-empty AX title seen per window, from the snapshot or the AX fast path, with the PID it
    /// belonged to (bevel-uidk). Without Screen Recording, kCGWindowName is blank and AX is a
    /// window's only title source — so when its app stops answering AX (a hung main thread: OrbStack
    /// at 100% CPU timed out on every query), the window lost its title, died at the no-title gate,
    /// and only flashed in when a stray AX event got through. Pruned each reconcile to the windows CG
    /// still lists. Guarded by `stateLock`.
    private var axTitleMemory: [CGWindowID: (pid: pid_t, title: String)] = [:]

    /// Running-but-windowless regular apps (bevel-ww71), keyed by bundle id. Each is a synthetic
    /// TaskbarWindow (windowID "app:<bundle>", isAppPresence=true, no frame) diffed + emitted on the
    /// Changes stream exactly like windows. Guarded by `stateLock` alongside `windowStore`.
    private var appStore: [String: Bevel_Helper_V1_TaskbarWindow] = [:]

    /// True once `appStore` holds a real computation — by the first reconcile, or seeded by an
    /// `enumerateWindows` call that beat it (bevel-p7ia). Guarded by `stateLock`.
    private var appStorePrimed = false

    /// False until the first reconcile pass has populated `windowStore`/`appStore` (bevel-qb19):
    /// the initial fill must not count as "every window newly appeared", or every background app
    /// would raise attention the moment the helper starts. Guarded by `stateLock`.
    private var storePrimed = false

    /// App-icon PNG cache keyed by bundle id. The reconciliation poll now builds
    /// full descriptors (icons included) every ~1s, so re-rendering each app's icon
    /// from disk on every tick would be wasteful — cache the PNG once per bundle id.
    /// Guarded by its own lock so the slow render never blocks `stateLock`.
    private let iconCacheLock = NSLock()
    private var iconCache: [String: Data] = [:]

    /// Per-pid AXObservers.
    private var axObservers: [pid_t: AXObserver] = [:]

    /// Dedicated CFRunLoop that actually pumps the AXObservers and the NSWorkspace
    /// app-launch hook. Without this, observer sources were added to `CFRunLoopGetCurrent()`
    /// inside the poll `Task` (a cooperative-pool thread that never runs a run loop), so AX
    /// notifications never fired and the 1s poll was the ONLY detector — the "new windows
    /// appear ~1s late" bug. Set once on the AX thread; read after `axRunLoopReady`.
    private var axRunLoop: CFRunLoop?
    private let axRunLoopReady = DispatchSemaphore(value: 0)
    /// Token for the NSWorkspace didLaunchApplication observer, so it can be removed
    /// on shutdown. Assigned on the AX thread before `axRunLoopReady` is signalled and
    /// read after `shutdown()`, so the semaphore provides the necessary ordering.
    private var launchObserverToken: NSObjectProtocol?
    /// NSWorkspace app-activation hook token. Fires the instant the frontmost app changes — the
    /// signal AX's per-app window notifications miss on an app-to-app switch (Cmd-Tab, Dock, clicking
    /// another app's window), so the taskbar pressed-state can follow focus that didn't originate
    /// from a taskbar click. Same lifetime/threading contract as `launchObserverToken`.
    private var activateObserverToken: NSObjectProtocol?
    /// While `WindowActivator.perform` runs, `didActivateApplication` can fire with AX still
    /// pointing at a Jump sibling on a hidden Space — that would stamp the wrong pressed button.
    /// Guarded by `stateLock`; Activate/RestoreAndActivate set it around the ladder and then emit
    /// an explicit `.focused` for the requested `cgID`.
    private var suppressActivateFocusBroadcast = false
    /// NSWorkspace active-Space-change hook token. Fires when the user switches macOS Spaces
    /// (desktops). Each Space shows a different on-screen window set, but AX/CGWindowList emit no
    /// per-window notification for the switch, so without this the taskbar could only converge on
    /// the 500ms poll — and a poll that lands mid-animation reads the transient on-screen set, so it
    /// took "a few rounds" to settle. Same lifetime/threading contract as `launchObserverToken`.
    private var spaceObserverToken: NSObjectProtocol?
    /// Pending settle-delayed reconcile scheduled by the Space-change hook. Cancelled and replaced
    /// on each notification so a burst of rapid Space flips coalesces into ONE trailing reconcile.
    /// Guarded by `observerLock` (assigned on the main-thread handler, cleared on a global queue).
    private var spaceReconcileWork: DispatchWorkItem?
    /// Serializes observer registration, which can now come from two threads (the poll's
    /// `ensureObservers` and the launch hook's `addObserver`).
    private let observerLock = NSLock()

    /// Active Changes subscribers. Each holds the gRPC response writer directly,
    /// so the stream stays open until cancelled (no AsyncStream lifecycle pitfalls).
    /// Writes are serialized via `_writeQueue` (gRPC writers are not concurrent-safe).
    private var subscribers: [UUID: RPCWriter<Bevel_Helper_V1_WindowChange>] = [:]
    private let writeQueue = DispatchQueue(label: "bevel.window.changes.write")
    private var pollTask: Task<Void, Never>?

    /// Whether the service has been shut down.
    private var isShutdown = false

    /// Debug window enumeration to stderr (relayed to the app log) when
    /// BEVEL_DEBUG_WINDOWS=1. Explains why each candidate window is kept or dropped.
    private let debugWindows = ProcessInfo.processInfo.environment["BEVEL_DEBUG_WINDOWS"] == "1"

    private func dbg(_ msg: @autoclosure () -> String) {
        guard debugWindows else { return }
        FileHandle.standardError.write(Data(("[BEVEL-WIN] " + msg() + "\n").utf8))
    }

    // MARK: - Init / Deinit

    init(expectedKey: String, parentPID: pid_t = 0) {
        self.expectedKey = expectedKey
        self.parentPID = parentPID
        startAXRunLoopThread() // must be ready before any observer is registered
        startReconciliationPoll()
    }

    deinit {
        shutdown()
    }

    func shutdown() {
        stateLock.lock()
        isShutdown = true
        stateLock.unlock()

        pollTask?.cancel()

        // Remove the NSWorkspace launch hook so it can't invoke addObserver after
        // shutdown. Nil'd out so a second shutdown()/deinit is a no-op.
        if let token = launchObserverToken {
            NSWorkspace.shared.notificationCenter.removeObserver(token)
            launchObserverToken = nil
        }
        if let token = activateObserverToken {
            NSWorkspace.shared.notificationCenter.removeObserver(token)
            activateObserverToken = nil
        }
        // Remove the Space-change hook and cancel any pending settle-delayed reconcile so it
        // can't fire a reconcile after teardown.
        if let token = spaceObserverToken {
            NSWorkspace.shared.notificationCenter.removeObserver(token)
            spaceObserverToken = nil
        }
        observerLock.lock()
        spaceReconcileWork?.cancel()
        spaceReconcileWork = nil
        observerLock.unlock()

        // Tear down AXObservers (and their run-loop sources) BEFORE the run loop is
        // stopped and before the instance can be deallocated — see removeAllObservers.
        removeAllObservers()
        if let runLoop = axRunLoop { CFRunLoopStop(runLoop) }
        finishAllSubscribers()
    }

    // MARK: - RegistrableRPCService

    func registerMethods<Transport: ServerTransport>(with router: inout RPCRouter<Transport>) {
        let serviceName = "bevel.helper.v1.WindowService"

        // ── ListWindows ──────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "ListWindows"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_ListWindowsRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_ListWindowsReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                let windows = self.enumerateWindows(skipIcons: req.message.skipIcons)
                var reply = Bevel_Helper_V1_ListWindowsReply()
                reply.windows = windows
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── Activate ─────────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Activate"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_ActivateReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.activateWindow(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_ActivateReply())
                )
            }
        )

        // ── Minimize ─────────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Minimize"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_MinimizeReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.minimizeWindow(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_MinimizeReply())
                )
            }
        )

        // ── Restore ──────────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Restore"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_RestoreReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.restoreWindow(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_RestoreReply())
                )
            }
        )

        // ── RestoreAndActivate (bevel-nxic) ────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "RestoreAndActivate"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_ActivateReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.restoreAndActivate(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_ActivateReply())
                )
            }
        )

        // ── Close ────────────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Close"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_CloseReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.closeWindow(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_CloseReply())
                )
            }
        )

        // ── Zoom (bevel-kpkx) ────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Zoom"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_WindowRef>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_ZoomReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.zoomWindow(windowID: req.message.windowID)
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_ZoomReply())
                )
            }
        )

        // ── TerminateApp ─────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "TerminateApp"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_TerminateAppRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_TerminateAppReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                let ok = self.terminateApp(bundleID: req.message.bundleID, force: req.message.force)
                var reply = Bevel_Helper_V1_TerminateAppReply()
                reply.ok = ok
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── HideApp (bevel-d2j9) ──────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "HideApp"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_HideAppRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_HideAppReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                let ok = self.hideApp(bundleID: req.message.bundleID)
                var reply = Bevel_Helper_V1_HideAppReply()
                reply.ok = ok
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── Reposition ────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Reposition"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_RepositionRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_RepositionReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                try self.repositionWindow(
                    windowID: req.message.windowID,
                    target: req.message.target,
                    expected: req.message.hasExpected ? req.message.expected : nil
                )
                return StreamingServerResponse(
                    single: ServerResponse(message: Bevel_Helper_V1_RepositionReply())
                )
            }
        )

        // ── CaptureWindow ─────────────────────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "CaptureWindow"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_CaptureWindowRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_CaptureWindowReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                var reply = Bevel_Helper_V1_CaptureWindowReply()
                if let cgID = CGWindowID(req.message.windowID) {
                    reply.png = await self.captureWindowThumbnail(
                        windowID: cgID,
                        maxWidth: Int(req.message.maxWidth),
                        maxHeight: Int(req.message.maxHeight)
                    )
                }
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── ListSpaces (bevel-44vg SPIKE) ─────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "ListSpaces"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_ListSpacesRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_ListSpacesReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                var reply = Bevel_Helper_V1_ListSpacesReply()
                reply.spaces = self.listSpaces(windowID: req.message.windowID)
                // The Space the requested window lives on, 0 when none/unknown (bevel-44vg review):
                // the "Move to Space" menu disables THAT row, not the display's current Space.
                if let cgID = CGWindowID(req.message.windowID) {
                    reply.windowSpaceID = UInt64(SkyLight.spaceIDs(ofWindow: cgID).first ?? 0)
                }
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── MoveWindowToSpace (bevel-44vg SPIKE) ──────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "MoveWindowToSpace"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_MoveWindowToSpaceRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_MoveWindowToSpaceReply>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                let req = try await ServerRequest(stream: request)
                // Int(exactly:) — a plain Int(...) would TRAP on a space id ≥ 2^63 (bevel-44vg review).
                let ok = try self.moveWindowToSpace(
                    windowID: req.message.windowID, spaceID: req.message.spaceID,
                    ownerPID: req.message.ownerPid)
                var reply = Bevel_Helper_V1_MoveWindowToSpaceReply()
                reply.ok = ok
                return StreamingServerResponse(single: ServerResponse(message: reply))
            }
        )

        // ── Changes (server-streaming) ───────────────────────────────────
        router.registerHandler(
            forMethod: MethodDescriptor(fullyQualifiedService: serviceName, method: "Changes"),
            deserializer: ProtobufDeserializer<Bevel_Helper_V1_ChangesRequest>(),
            serializer: ProtobufSerializer<Bevel_Helper_V1_WindowChange>(),
            handler: { [weak self] request, context in
                guard let self else {
                    throw RPCError(code: .internalError, message: "WindowService deallocated")
                }
                try AuthInterceptor.authenticate(
                    request.metadata,
                    expectedKey: self.expectedKey,
                    expectedCapability: "window"
                )
                _ = try await ServerRequest(stream: request)

                return StreamingServerResponse(
                    of: Bevel_Helper_V1_WindowChange.self
                ) { [weak self] writer in
                    guard let self else {
                        return [:]
                    }
                    // 1. Emit full snapshot, then register the writer as a
                    //    live subscriber. reconcile()/AXObserver feed it until the
                    //    client disconnects (the producer Task is cancelled).
                    let windows = self.enumerateWindows()
                    for win in windows {
                        var change = Bevel_Helper_V1_WindowChange()
                        change.kind = .snapshot
                        change.window = win
                        try await writer.write(change)
                    }
                    let subID = self.addSubscriber(writer)
                    // Remove this subscriber whenever the producer ends — whether the
                    // loop below falls through on cancellation or Task.sleep throws when
                    // the client disconnects. Without this, disconnected clients' writers
                    // accumulate in `subscribers` forever.
                    defer { self.removeSubscriber(subID) }
                    // Hold the writer open until the client disconnects; the producer
                    // Task is cancelled on disconnect, ending this loop.
                    while !Task.isCancelled {
                        try await Task.sleep(nanoseconds: 1_000_000_000)
                    }
                    return [:]
                }
            }
        )
    }

    // MARK: - Window enumeration

    /// Fetch layer-0 CGWindowList entries (excluding our own process and desktop
    /// elements). `.optionAll` includes minimized/off-screen windows, which is
    /// required so minimized windows stay listed (bevel-m2.3).
    /// Captures a PNG thumbnail of the window with the given CGWindowID via ScreenCaptureKit, scaled to
    /// fit maxWidth x maxHeight (0 = a 240x160 default), preserving aspect. Empty Data if unavailable
    /// (no Screen Recording permission, window gone, or capture error) — the caller shows no preview.
    private func captureWindowThumbnail(windowID: CGWindowID, maxWidth: Int, maxHeight: Int) async -> Data {
        guard CGPreflightScreenCaptureAccess() else { return Data() }
        let maxW = maxWidth > 0 ? Double(maxWidth) : 240
        let maxH = maxHeight > 0 ? Double(maxHeight) : 160

        // Fast path (bevel-c04q, unified in bevel-tzx): the legacy CG capture now lives in ONE place —
        // LegacyWindowCapture.image(windowID:) + png(from:maxW:maxH:). ~10–50× cheaper than a cold
        // SCShareableContent + SCScreenshotManager round-trip for hover thumbnails; fall back to
        // ScreenCaptureKit for minimized / complex windows when it returns no pixels.
        if let cg = LegacyWindowCapture.image(windowID: windowID),
           let fast = LegacyWindowCapture.png(from: cg, maxW: maxW, maxH: maxH), !fast.isEmpty {
            return fast
        }

        // Bound the whole capture (cold SCShareableContent + screenshot) so a slow first-call CGS/SCK
        // init after a Screen-Recording grant can never hang the RPC (bevel-1275). On timeout the caller
        // keeps the limited-mode app icon — identical to any other capture failure. The .NET side carries
        // its own deadline too; this is the belt-and-suspenders leg inside the helper.
        guard let capture = captures.begin(limit: 2.5) else { return Data() }
        let result = await Self.withTimeout(seconds: 2.5) { [captures] in
            defer { captures.end(capture) }
            // onScreenWindowsOnly:false so MINIMIZED windows are still capturable — the rest of the helper
            // deliberately supports minimized windows (bevel-m2.3), and the taskbar hovers them too. Otherwise
            // hovering a minimized item silently falls back to title-only (review: swift-ios).
            guard let content = try? await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false),
                  let scWindow = content.windows.first(where: { $0.windowID == windowID }) else {
                return Data()
            }
            let w = scWindow.frame.width, h = scWindow.frame.height
            guard w > 1, h > 1 else { return Data() }
            let fit = min(maxW / w, maxH / h, 1.0)      // never upscale past the window's point size
            let scale = fit * 2                          // capture at 2x the fitted size → crisp downscale in the UI
            let config = SCStreamConfiguration()
            config.width = max(2, Int(w * scale))
            config.height = max(2, Int(h * scale))
            config.showsCursor = false
            config.ignoreShadowsSingleWindow = true
            let filter = SCContentFilter(desktopIndependentWindow: scWindow)
            guard let cgImage = try? await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config) else {
                return Data()
            }
            return NSBitmapImageRep(cgImage: cgImage).representation(using: .png, properties: [:]) ?? Data()
        }
        return result ?? Data()
    }

    /// Runs `operation` but returns nil if it hasn't finished within `seconds` — a bound around a
    /// cold/wedged ScreenCaptureKit init so a slow first capture can't hang the RPC (bevel-1275). The
    /// caller treats nil as "capture unavailable" (limited-mode icon). Not a task group: a group waits for
    /// all its children, also for one that ignores cancellation.
    static func withTimeout<T: Sendable>(seconds: Double, _ operation: @escaping @Sendable () async -> T?) async -> T? {
        await withCheckedContinuation { continuation in
            let answer = FirstAnswer<T>(continuation)
            let work = Task { answer.give(await operation()) }
            Task {
                try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
                answer.give(nil)
                work.cancel()
            }
        }
    }

    /// Resumes a continuation with the first answer and ignores the second.
    private final class FirstAnswer<T: Sendable>: @unchecked Sendable {
        private let lock = NSLock()
        private var continuation: CheckedContinuation<T?, Never>?

        init(_ continuation: CheckedContinuation<T?, Never>) { self.continuation = continuation }

        func give(_ value: T?) {
            let waiting: CheckedContinuation<T?, Never>? = lock.withLock {
                defer { continuation = nil }
                return continuation
            }
            waiting?.resume(returning: value)
        }
    }

    /// The ScreenCaptureKit captures that have not come back. While one is overdue, a new one would only
    /// get stuck behind it.
    final class RunningCaptures: @unchecked Sendable {
        private let lock = NSLock()
        private var started: [UUID: Date] = [:]

        func begin(limit: TimeInterval, now: Date = Date()) -> UUID? {
            lock.withLock {
                if started.values.contains(where: { now.timeIntervalSince($0) > limit }) { return nil }
                let id = UUID()
                started[id] = now
                return id
            }
        }

        func end(_ id: UUID) {
            lock.withLock { _ = started.removeValue(forKey: id) }
        }
    }

    private let captures = RunningCaptures()

    private func layer0Entries(options: CGWindowListOption) -> [[String: Any]] {
        let ownPID = getpid()
        guard let cgWindows = CGWindowListCopyWindowInfo(
            [options, .excludeDesktopElements],
            kCGNullWindowID
        ) as? [[String: Any]] else {
            return []
        }
        return cgWindows.filter {
            let owner = $0[kCGWindowOwnerPID as String] as? pid_t ?? -1
            return ($0[kCGWindowLayer as String] as? Int32 ?? 99) == 0
                && owner != ownPID
        }
    }

    // MARK: - Snapshot pass

    /// Everything ONE listing pass learns once and shares with every `describe()` call, so a pass is
    /// a consistent picture (one CG query, one AX correlation, one Spaces read) instead of each
    /// window re-deriving its own slightly different world.
    private struct SnapshotPass {
        /// CGWindowList layer-0 entries, front-to-back (z-order).
        let entries: [[String: Any]]
        let axMap: [CGWindowID: AXUIElement]
        /// The effective foreign frontmost app — the one whose window gets the pressed state.
        let foregroundPID: pid_t?
        let spaces: SpaceContext
        /// Ids CG reports on-screen. Precomputed: a pass sees thousands of layer-0 ghost entries, and a
        /// per-window linear scan of `entries` made a pass O(n²).
        let onScreen: Set<CGWindowID>
        /// Rank of each on-screen window in true front-to-back order (0 = frontmost). Sourced from the
        /// on-screen-only CG list — the `.optionAll` list's order is NOT depth.
        let zRank: [CGWindowID: Int]
        /// True once the first reconcile has primed the stores — before that, "not in the store"
        /// just means "initial fill", not "newly appeared" (bevel-qb19).
        let primed: Bool
        /// PIDs whose AX tree answered the window query this pass (bevel-rozb) — see
        /// `correlateAXElementsReportingAnswered`.
        let axAnsweredPIDs: Set<pid_t>
        /// Unix-ms clock read ONCE per pass (bevel-qb19 review: one read per pass, not per window,
        /// so every stamp in a pass shares one timestamp).
        let nowMs: UInt64
        /// `NSWorkspace.runningApplications` read ONCE per pass, keyed by PID. Window admission falls
        /// back to it and app presence reads it, so the two can never disagree within a pass.
        let runningApps: [pid_t: NSRunningApplication]
        /// Which windows needed a fallback rung this pass — reported by `reportResolution`, always on.
        let resolution = ResolutionTally()

        func isOnScreen(_ id: CGWindowID) -> Bool { onScreen.contains(id) }
    }

    /// Capture one pass. `forReconcile` marks the 500ms poll, the only caller that has side effects:
    /// it registers AX observers for new window owners and advances the off-screen tombstone
    /// counters (ListWindows/snapshot calls must stay read-only or they would double-count ticks).
    private func beginPass(forReconcile: Bool) -> SnapshotPass {
        let entries = layer0Entries(options: .optionAll)
        let pids = Set(entries.compactMap { $0[kCGWindowOwnerPID as String] as? pid_t })
        if forReconcile { ensureObservers(for: pids) }
        let correlation = correlateAXElementsReportingAnswered(forPIDs: pids, entries: entries)
        let axMap = correlation.map
        let ids = entries.compactMap { $0[kCGWindowNumber as String] as? CGWindowID }
        let onScreen = Set(entries.compactMap { entry -> CGWindowID? in
            (entry[kCGWindowIsOnscreen as String] as? Bool) == true ? entry[kCGWindowNumber as String] as? CGWindowID : nil
        })
        let pass = SnapshotPass(
            entries: entries,
            axMap: axMap,
            foregroundPID: effectiveForeignFrontmost(NSWorkspace.shared.frontmostApplication?.processIdentifier),
            spaces: SpaceContext.capture(),
            onScreen: onScreen,
            zRank: trueZOrder(),
            primed: stateLock.withLock { storePrimed },
            axAnsweredPIDs: correlation.answered,
            nowMs: AttentionPolicy.nowUnixMs(),
            runningApps: Dictionary(
                NSWorkspace.shared.runningApplications.map { ($0.processIdentifier, $0) },
                uniquingKeysWith: { first, _ in first })
        )
        if forReconcile {
            offscreenTracker.advance(
                candidates: Set(ids.filter { axMap[$0] == nil && !onScreen.contains($0) }),
                listed: Set(ids)
            )
            let listed = Set(ids)
            stateLock.withLock { axTitleMemory = axTitleMemory.filter { listed.contains($0.key) } }
        }
        return pass
    }

    /// Front-to-back rank of every on-screen layer-0 window. A separate, small query on purpose:
    /// only `.optionOnScreenOnly` is ordered by depth.
    private func trueZOrder() -> [CGWindowID: Int] {
        var rank: [CGWindowID: Int] = [:]
        for entry in layer0Entries(options: .optionOnScreenOnly) {
            if let id = entry[kCGWindowNumber as String] as? CGWindowID { rank[id] = rank.count }
        }
        return rank
    }

    /// The taskbar's windows for a pass, with the pressed state resolved. This is the
    /// single readable chain: admit each CG entry (`describe`) → resolve which one has focus.
    private func listWindows(_ pass: SnapshotPass, skipIcons: Bool = false) -> [Bevel_Helper_V1_TaskbarWindow] {
        var kept = pass.entries.compactMap { describe(entry: $0, pass: pass, skipIcons: skipIcons) }
        markFocusedWindow(in: &kept, pass: pass)
        return kept
    }

    /// Press exactly one window: the foreground app's focused one (see `FocusResolver` for the
    /// ladder — identity, nothing-focused, unidentifiable-focus fallback).
    private func markFocusedWindow(in kept: inout [Bevel_Helper_V1_TaskbarWindow], pass: SnapshotPass) {
        guard let fpid = pass.foregroundPID else { return }
        let candidates = kept.compactMap { win -> FocusResolver.Candidate? in
            guard win.pid == Int32(fpid), let id = CGWindowID(win.windowID) else { return nil }
            return FocusResolver.Candidate(
                cgID: id,
                isOnScreen: pass.isOnScreen(id),
                isMinimized: win.isMinimized,
                axElement: pass.axMap[id],
                zRank: pass.zRank[id] ?? Int.max
            )
        }
        guard !candidates.isEmpty else { return }

        let evidence = FocusEvidence.read(pid: fpid)
        let focused = FocusResolver.focusedWindow(evidence: evidence, windows: candidates)
        dbg("focus pid=\(fpid) evidence=\(evidence.debugLabel) → \(focused.map { "cg=\($0)" } ?? "none")")
        if let focused, let idx = kept.firstIndex(where: { $0.windowID == String(focused) }) {
            kept[idx].isFocused = true
        }
    }

    // MARK: - Admission

    /// bevel-qb19: the attention stamp for one admitted WINDOW in a pass — the call site that owns
    /// the pass-level guards, extracted as internal so tests drive it without a live WindowServer:
    /// - the initial fill (`!primed`) NEVER stamps. Before the first reconcile primes the store,
    ///   "not in the store" means initial fill, not "newly appeared" — stamping there pulsed every
    ///   background window at helper start (a pulse storm, permanent until activated);
    /// - the clock is `pass.nowMs`, read once per pass in `beginPass`.
    internal static func attentionStamp(
        primed: Bool,
        previousMatches: Bool,
        previous: Bevel_Helper_V1_TaskbarWindow?,
        currentTitle: String,
        pid: pid_t,
        foregroundPID: pid_t?,
        nowMs: UInt64
    ) -> UInt64 {
        if !primed { return 0 }
        return AttentionPolicy.attentionAt(
            existed: previousMatches,
            previousTitle: previousMatches ? previous!.title : "",
            previousAttentionAt: previousMatches ? previous!.attentionAt : 0,
            currentTitle: currentTitle,
            pid: pid,
            foregroundPID: foregroundPID,
            nowMs: nowMs)
    }

    /// bevel-qb19: the attention stamp for an app-presence (windowless) entry — stamped only on a
    /// GENUINE app launch while backgrounded. The last window of a backgrounded app closing also
    /// surfaces the app as a presence entry, but that is NOT a launch bounce (the icon-only button
    /// must not pulse), so `ownedWindowLastPass` suppresses it. Internal so tests drive the call site.
    internal static func appPresenceStamp(
        primed: Bool,
        previouslyPresent: Bool,
        previousAttentionAt: UInt64,
        appPID: pid_t,
        foregroundPID: pid_t?,
        ownedWindowLastPass: Bool,
        nowMs: UInt64
    ) -> UInt64 {
        if previouslyPresent { return previousAttentionAt }   // sticky across passes
        if !primed { return 0 }                                // initial fill
        if appPID == 0 || appPID == foregroundPID { return 0 } // foreground app never raises
        if ownedWindowLastPass { return 0 }                    // last-window-close ≠ launch
        return nowMs
    }

    /// Build a full `TaskbarWindow` descriptor for a CGWindowList entry, or nil when the entry is not
    /// a taskbar window. Shared by BOTH `enumerateWindows()` (ListWindows + Changes snapshot) AND the
    /// reconciliation poll so the two paths produce identical descriptors (bevel-m2.1 / bevel-m2.3).
    ///
    /// Reads top to bottom as the admission pipeline: Dock app? → descriptor → AX state → stable
    /// title → ordered drop gates. Focus is NOT decided here — it is per-app, so the pass resolves it
    /// once for the foreground app (`markFocusedWindow`).
    private func describe(entry: [String: Any], pass: SnapshotPass, skipIcons: Bool = false) -> Bevel_Helper_V1_TaskbarWindow? {
        guard let cgID = entry[kCGWindowNumber as String] as? CGWindowID else { return nil }
        let pid = entry[kCGWindowOwnerPID as String] as? pid_t ?? 0
        guard let app = dockApp(pid: pid, cgID: cgID, ownerName: entry[kCGWindowOwnerName as String] as? String ?? "?", pass: pass)
        else { return nil }

        var win = baseDescriptor(entry: entry, cgID: cgID, pid: pid, app: app, skipIcons: skipIcons)

        if let axWin = pass.axMap[cgID] {
            if let reason = applyAXState(to: &win, axWin: axWin) {
                dbg("drop cg=\(cgID) '\(win.appName)' reason=\(reason)")
                return nil
            }
            rememberAXTitle(win.title, cgID: cgID, pid: pid)
        }

        // AX/CG can expose an empty title for one reconciliation tick while an existing window is
        // being renamed. Identity is the stable CGWindowID, not its mutable title: retain the last
        // accepted title while that same PID/window remains AX-correlated. Without this, the no-title
        // gate below emits CLOSED then OPENED on the next 500ms poll, making the button shrink and
        // regrow instead of updating in place.
        let (previous, remembered) = stateLock.withLock { (windowStore[cgID], axTitleMemory[cgID]) }
        let previousMatches = previous != nil && previous!.pid == win.pid
        let lastTitle = previousMatches && !previous!.title.isEmpty
            ? previous!.title
            : (remembered?.pid == pid ? remembered?.title : nil)
        win.title = titleForStableDiff(current: win.title, previous: lastTitle, hasAXWindow: pass.axMap[cgID] != nil,
                                       appAXAnswered: pass.axAnsweredPIDs.contains(pid))

        // Attention signal (bevel-qb19): stamp the moment this window newly appeared or its title
        // changed while its app is NOT the foreground app. The Dock AX tree exposes no
        // requestUserAttention state (spike 2026-11), so this is the observable proxy. Sticky
        // across passes (a re-poll or frame-only change never retriggers), cleared when the app
        // is foreground, and suppressed on the initial fill (pass.primed) so shell start doesn't
        // pulse every background app. Never inferred from title CONTENT — only the fact of change.
        win.attentionAt = Self.attentionStamp(
            primed: pass.primed,
            previousMatches: previousMatches,
            previous: previous,
            currentTitle: win.title,
            pid: pid,
            foregroundPID: pass.foregroundPID,
            nowMs: pass.nowMs)

        if let reason = dropReason(for: win, cgID: cgID, entry: entry, pass: pass) {
            dbg("drop cg=\(cgID) '\(win.appName)' reason=\(reason)")
            return nil
        }

        // Spaces facts, resolved ONCE per admitted window and only after the drop gates — a rejected
        // entry must not cost a WindowServer round trip, and `CGSCopySpacesForWindows` is per-window.
        // These two tell a consumer acting on geometry what the frame alone cannot: whether an
        // overlap with shell chrome is real (bevel-ex8n). Both fail closed on a dlsym miss.
        let spaceIDs = pass.spaces.spaceIDs(of: cgID)
        win.isOnOtherSpace = pass.spaces.isOnOtherSpace(spaces: spaceIDs)
        win.isFullscreen = pass.spaces.isOnFullscreenSpace(spaces: spaceIDs)

        dbg("keep cg=\(cgID) '\(win.appName)' title='\(win.title)' min=\(win.isMinimized) frame=\(win.frame.width)x\(win.frame.height) hasAX=\(pass.axMap[cgID] != nil) fs=\(win.isFullscreen) otherSpace=\(win.isOnOtherSpace)")
        return win
    }

    /// Only apps that appear in the Dock (regular activation policy) belong on the taskbar — this
    /// drops menu-bar-only agents (.accessory) and background daemons (.prohibited).
    /// The owner is resolved through `RunningAppResolver` (per-PID lookup → pass snapshot → cached
    /// answer for a still-alive process) — a single nil from the per-PID call is not proof of exit.
    private func dockApp(pid: pid_t, cgID: CGWindowID, ownerName: String, pass: SnapshotPass) -> NSRunningApplication? {
        let cached = stateLock.withLock { resolvedAppCache[pid] }
        guard let (app, source) = RunningAppResolver.resolve(
            pid: pid,
            lookup: { NSRunningApplication(processIdentifier: $0) },
            snapshot: pass.runningApps,
            cached: cached,
            isAlive: RunningAppResolver.isAlive,
            sameProcess: { app, pid in
                guard let expected = app.executableURL?.path else { return false }
                return RunningAppResolver.executablePath(of: pid) == expected
            })
        else {
            if cached != nil, RunningAppResolver.isAlive(pid) { pass.resolution.lostAlive.append((pid, ownerName)) }
            dbg("drop cg=\(cgID) '\(ownerName)' pid=\(pid) reason=no-running-app")
            return nil
        }
        guard app.activationPolicy == .regular else {
            dbg("drop cg=\(cgID) '\(app.localizedName ?? ownerName)' pid=\(pid) reason=activationPolicy=\(app.activationPolicy.rawValue)")
            return nil
        }
        if source != .lookup { pass.resolution.rescued.append((pid, app.localizedName ?? ownerName, source)) }
        if source != .cache { stateLock.withLock { resolvedAppCache[pid] = app } }
        return app
    }

    private func baseDescriptor(
        entry: [String: Any], cgID: CGWindowID, pid: pid_t, app: NSRunningApplication, skipIcons: Bool = false
    ) -> Bevel_Helper_V1_TaskbarWindow {
        var win = Bevel_Helper_V1_TaskbarWindow()
        win.windowID = String(cgID)
        win.title = entry[kCGWindowName as String] as? String ?? ""
        win.appName = app.localizedName ?? (entry[kCGWindowOwnerName as String] as? String ?? "")
        win.appBundleID = app.bundleIdentifier ?? ""
        win.appBundlePath = Self.bundlePath(of: app)
        win.pid = Int32(pid)

        // App icon as PNG (best-effort; empty when unavailable), cached per bundle id.
        // Skip when skipIcons is true to avoid IPC overhead on reconcile polls.
        if !skipIcons && !win.appBundleID.isEmpty {
            win.appIconPng = cachedAppIconPNG(bundleID: win.appBundleID)
        }

        if let bounds = entry[kCGWindowBounds as String] as? NSDictionary {
            var rect = Bevel_Helper_V1_PixelRect()
            rect.x = clampToInt32((bounds["X"] as? CGFloat) ?? 0)
            rect.y = clampToInt32((bounds["Y"] as? CGFloat) ?? 0)
            rect.width = clampToInt32((bounds["Width"] as? CGFloat) ?? 0)
            rect.height = clampToInt32((bounds["Height"] as? CGFloat) ?? 0)
            win.frame = rect
        }
        return win
    }

    /// The owning app's on-disk path (bevel-4nct): the bundle URL for a bundled app
    /// ("/Applications/Safari.app"), falling back to the executable URL for an unbundled process.
    /// Empty when neither is known. Drives the taskbar's "Show in Finder" verb.
    private static func bundlePath(of app: NSRunningApplication) -> String {
        app.bundleURL?.path ?? app.executableURL?.path ?? ""
    }

    /// Fold the window's live AX state into the descriptor: minimized flag, AX title fallback.
    /// Returns a drop reason when AX proves this is not a standard window.
    private func applyAXState(to win: inout Bevel_Helper_V1_TaskbarWindow, axWin: AXUIElement) -> String? {
        // isMinimized — read FIRST, because the subrole filter below must exempt minimized windows
        // (bevel-m2.3). Minimized windows are off-screen, so `.optionAll` is required on the CG query.
        var minVal: CFTypeRef?
        let minRes = AXUIElementCopyAttributeValue(axWin, kAXMinimizedAttribute as CFString, &minVal)
        win.isMinimized = (minRes == .success) && (minVal as? Bool == true)

        // Standard windows only — excludes panels, sheets, popovers and other non-standard subroles
        // that regular apps also expose at layer 0. Minimized windows are exempt: some apps (Jump
        // Desktop) report a non-standard subrole such as AXDialog for a *miniaturized* window that
        // was a real taskbar window and must stay listed (bevel-m2.3).
        if !win.isMinimized, let subrole = nonStandardSubrole(of: axWin) {
            return "subrole=\(subrole)"
        }

        // kCGWindowName needs Screen Recording (often not granted → empty); AX titles need only
        // Accessibility, so read from AX whenever the CG title is blank.
        if win.title.isEmpty {
            var titleVal: CFTypeRef?
            if AXUIElementCopyAttributeValue(axWin, kAXTitleAttribute as CFString, &titleVal) == .success,
               let t = titleVal as? String {
                win.title = t
            }
        }
        return nil
    }

    /// The ordered drop gates. First hit wins and names itself for the debug log. The gates are
    /// independent (every one is a plain drop), so order only decides which reason is reported and
    /// keeps the expensive ones behind the cheap ones.
    private func dropReason(
        for win: Bevel_Helper_V1_TaskbarWindow,
        cgID: CGWindowID,
        entry: [String: Any],
        pass: SnapshotPass
    ) -> String? {
        let pid = pid_t(win.pid)
        let hasAX = pass.axMap[cgID] != nil
        // A zero-area layer-0 window is a system overlay / off-screen scaffolding, not a user
        // window. Minimized windows are exempt (they may report no on-screen frame).
        if (win.frame.width <= 0 || win.frame.height <= 0) && !win.isMinimized { return "zero-frame" }
        // Every genuine user window exposes a title (AX or CG); the flood of title-less layer-0
        // windows (30px strips, 1x1/64x64/500x500 placeholders) are not real windows.
        if win.title.isEmpty && !win.isMinimized { return "no-title hasAX=\(hasAX)" }
        // bevel-2hk9: a TITLED but tiny ON-SCREEN window with no AX element is Electron-style
        // scaffolding, not a user window — Beeper keeps a 10x10 shadow window (cg=16747) that
        // sails past the on-screen gate and becomes a second taskbar button. Real small
        // panels (136x32) expose an AX element, so they are exempt via hasAX. The gate is
        // scoped to on-screen entries: hasAX is also false for windows on OTHER Spaces
        // (AX lists only the current Space), and those must stay listed so activation can
        // switch to them — offscreenGhostReason gate 4 owns that decision, not this one.
        if let reason = tinyNoAXReason(width: Int(win.frame.width), height: Int(win.frame.height),
                                       hasAX: hasAX, isMinimized: win.isMinimized,
                                       isOnScreen: (entry[kCGWindowIsOnscreen as String] as? Bool) == true) {
            return reason
        }
        // Costly (a WindowServer round-trip per off-screen window), so it runs AFTER the cheap gates
        // above have already dropped the flood of title-less / zero-area ghosts.
        if let reason = offscreenGhostReason(cgID: cgID, hasAX: hasAX, entry: entry, spaces: pass.spaces,
                                             appAXAnswered: pass.axAnsweredPIDs.contains(pid)) {
            return reason
        }
        // Bevel hosts shell chrome AND ordinary apps (Filer) in the parent process: drop only
        // the reserved chrome surfaces and transient Avalonia popups, never the whole PID.
        if isShellChrome(pid: pid, title: win.title) { return "shell-chrome title='\(win.title)'" }
        if isBevelTransient(
            pid: pid, cgID: cgID, axMap: pass.axMap, isMinimized: win.isMinimized,
            frameWidth: Int(win.frame.width), frameHeight: Int(win.frame.height)) {
            return "bevel-transient title='\(win.title)'"
        }
        return nil
    }

    /// bevel-2hk9: pure gate for tiny AX-less windows. A user window smaller than 64x64 in BOTH
    /// dimensions with no AX element is scaffolding (measured: Beeper phantom 10x10; real small
    /// panels like 136x32 carry AX). Zero-area is handled by the earlier zero-frame gate, and
    /// minimized windows are exempt everywhere (they may report a stale tiny frame).
    internal func tinyNoAXReason(width: Int, height: Int, hasAX: Bool, isMinimized: Bool, isOnScreen: Bool) -> String? {
        guard isOnScreen, !isMinimized, !hasAX, width > 0, height > 0, width < 64, height < 64 else { return nil }
        return "tiny-no-ax \(width)x\(height)"
    }

    /// Closed-window removal (bevel-m2.3): a just-closed window leaves a CGWindowList tombstone whose
    /// name and bounds survive for a while, so it sails past every title/frame gate and the button
    /// lingers. A tombstone has no AX element and is off-screen — which is ALSO what a live window
    /// on another Space looks like (AX only lists the current Space). Only those two facts are
    /// ambiguous, so resolve them in order of certainty.
    ///
    /// EXECUTION ORDER (each gate's reason it can sit where it does):
    /// 0. Observe the window's alpha every pass — a window ever seen opaque was rendered, so a
    ///    later alpha=0 is an opacity hide, not an ordered-out window.
    /// 1. On-screen → always live. FIRST, so a transient known-empty Spaces answer during
    ///    fullscreen/Space-warp transitions can never drop a visible window.
    /// 2. On NO Space at all → ordered out, never shown (bevel-0mur). Runs even WITH an AX
    ///    element — minimized/hidden windows keep their Space, so only an ordered-out window
    ///    can be on no Space.
    /// 3. AX-correlated → live signal (minimized/hidden). Keep.
    /// 4. On a Space no display is showing → definitely live (a tombstone stays on the Space it
    ///    died on). Keep it, and activation will switch Spaces.
    /// 5. Off-screen, AX-less, alpha == 0 AND never observed opaque → also never shown: an
    ///    Electron `show: false` window reports alpha=0, and current macOS places it on the
    ///    CURRENT Space, so gate 2 no longer catches it (bevel-j48j). A Cmd-H hidden window keeps
    ///    alpha=1 (measured 2026-11-24), and an opacity-hidden window was once seen alpha>0, so
    ///    neither hits this gate. A missing alpha key (older macOS) reads as nil and fails open.
    /// 6. Off-screen, on the current Space, and the app's AX ANSWERED without listing it → closed
    ///    (bevel-rozb). An answering app lists its minimized and Cmd-H hidden windows too (measured:
    ///    HideTest cg=9848 hidden → still in AX), so absence is proof. Device 2026-11-28: Calendar
    ///    cg=7348 — app AX answered with zero windows — passed the tracker after ~4s and lived for
    ///    HOURS as a button whose preview was its last-drawn frame and whose Activate always failed.
    /// 7. Otherwise (the app's AX could not answer) live only once `OffscreenWindowTracker` has watched
    ///    it survive long enough; until then treat it as a tombstone.
    ///
    /// Internal for focused unit coverage via `@testable import BevelHelper`.
    func offscreenGhostReason(
        cgID: CGWindowID, hasAX: Bool, entry: [String: Any], spaces: SpaceContext,
        appAXAnswered: Bool = false
    ) -> String? {
        // Gate 0: record alpha before any early return, so a window seen opaque on-screen in an
        // earlier pass is never mistaken for ordered-out later.
        offscreenTracker.noteObservedAlpha(cgID, entry[kCGWindowAlpha as String] as? CGFloat)

        // Gate 1: on-screen windows are never ghosts.
        if (entry[kCGWindowIsOnscreen as String] as? Bool) == true { return nil }

        // One WindowServer round trip for both Space predicates (CGSCopySpacesForWindows is
        // per-window; `spaceIDs(of:)` collapses unknown to [], so use knownSpaceIDs to keep the
        // nil/[] distinction isOnNoSpace relies on).
        let sids = spaces.knownSpaceIDs(of: cgID)

        // Gate 2: never placed on any Space = ordered out, not hidden (Cmd-H / minimize keep their
        // Space). Time can't tell these apart — an unshown window outlives the tracker's window
        // forever — so this is decided before the tracker ever gets a vote (bevel-0mur).
        if spaces.isOnNoSpace(spaces: sids) { return "on-no-space (ordered out)" }

        // Gate 3: AX-correlated windows carry a live signal.
        guard !hasAX else { return nil }

        // Gate 4: a live window on an unshown Space stays listed so activation can switch to it.
        if spaces.isOnOtherSpace(spaces: sids ?? []) { return nil }

        // Gate 5: fully transparent AND never observed opaque = never rendered = ordered out
        // (bevel-j48j). Missing alpha key (older macOS) reads as nil → fails open to the tracker.
        if (entry[kCGWindowAlpha as String] as? CGFloat) == 0,
           offscreenTracker.maxObservedAlpha(cgID) == 0 {
            return "offscreen-no-ax alpha=0 (ordered out)"
        }

        // Gate 6: the app's AX answered and does not list this window → it was closed (bevel-rozb).
        if appAXAnswered { return "offscreen-no-ax (app AX lists no such window: closed)" }

        return offscreenTracker.isConfirmedLive(cgID) ? nil : "offscreen-no-ax (unconfirmed tombstone)"
    }

    /// Internal for focused unit coverage via `@testable import BevelHelper`.
    func isShellChrome(pid: pid_t, title: String) -> Bool {
        guard pid == parentPID else { return false }
        return title == "Bevel Desktop" || title == "Bevel Taskbar"
    }

    /// If `element` exposes a subrole that is NOT the standard document-window subrole, return it
    /// (for logging); otherwise nil. A missing or unreadable subrole counts as standard (nil) — the
    /// caller keeps the window. Centralizes the AXSubrole read shared by `describe()`,
    /// `isBevelTransient()`, and the AX-event fast-path so the three checks cannot drift.
    private func nonStandardSubrole(of element: AXUIElement) -> String? {
        var subroleVal: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, kAXSubroleAttribute as CFString, &subroleVal) == .success,
              let subrole = subroleVal as? String,
              subrole != kAXStandardWindowSubrole else { return nil }
        return subrole
    }

    /// Avalonia tooltip/menu popups from the shell process are layer-0 but not standard
    /// document windows. Without this filter, hovering a taskbar button spawns a tooltip
    /// window that becomes a phantom taskbar button and reflows the strip.
    func isBevelTransient(
        pid: pid_t,
        cgID: CGWindowID,
        axMap: [CGWindowID: AXUIElement],
        isMinimized: Bool,
        frameWidth: Int = 0,
        frameHeight: Int = 0
    ) -> Bool {
        guard pid == parentPID, !isMinimized else { return false }
        // Tooltip popups are small; File Manager / Explorer windows are not.
        if frameWidth > 0, frameHeight > 0, frameWidth < 320, frameHeight < 160 {
            return true
        }
        guard let axWin = axMap[cgID] else {
            // No AX correlation: treat as transient only when the surface is tooltip-sized
            // or the frame is unknown (common for ephemeral Avalonia popups).
            return frameWidth == 0 || frameHeight == 0
                || (frameWidth < 320 && frameHeight < 160)
        }
        return nonStandardSubrole(of: axWin) != nil
    }

    /// Resolve the effective frontmost *foreign* app for the current snapshot: the frontmost app
    /// when it is a REAL Dock app (.regular activation policy), else the last such app so our own
    /// .accessory shell chrome (taskbar/desktop) becoming frontmost does not clear the projection.
    ///
    /// In the split shell the taskbar/desktop run as separate .accessory processes; keying off
    /// `parentPID` (the headless core) misclassified them as foreign, so every taskbar interaction
    /// reset the projection and the snapshot reported nothing focused (SNAPSHOT focus=[]),
    /// collapsing the pressed state. Activation policy is the split-safe signal (bevel-nji
    /// follow-up). Computed ONCE per snapshot — the NSRunningApplication policy lookup and the
    /// shared-state update must not run per window.
    private func effectiveForeignFrontmost(_ frontmostPID: pid_t?) -> pid_t? {
        let frontmostIsForeign: Bool = frontmostPID.map { fpid in
            NSRunningApplication(processIdentifier: fpid)?.activationPolicy == .regular
        } ?? false
        return stateLock.withLock {
            if frontmostIsForeign, let frontmostPID {
                lastForeignFrontmostPID = frontmostPID
            }
            return frontmostIsForeign ? frontmostPID : lastForeignFrontmostPID
        }
    }

    /// Preserve presentation data across a transient observation gap without changing identity.
    /// The last title is kept while the window is still AX-correlated (a rename tick), or while its
    /// app's AX could not answer at all this pass (bevel-uidk): a timeout is "unknown", not "this
    /// window has no title". An app that ANSWERED without listing the window gets no carry-over —
    /// that is the closed/phantom case, which the gates must still see title-less.
    /// Internal for focused unit coverage via `@testable import BevelHelper`.
    func titleForStableDiff(current: String, previous: String?, hasAXWindow: Bool, appAXAnswered: Bool = true) -> String {
        guard current.isEmpty,
              hasAXWindow || !appAXAnswered,
              let previous,
              !previous.isEmpty
        else { return current }
        return previous
    }

    /// Record a window's AX-sourced title (blank titles are not evidence and are ignored).
    private func rememberAXTitle(_ title: String, cgID: CGWindowID, pid: pid_t) {
        guard !title.isEmpty else { return }
        stateLock.withLock { axTitleMemory[cgID] = (pid, title) }
    }

    /// Enumerate all layer-0 windows (including minimized), each with a full
    /// AX-correlated descriptor. Backs ListWindows and the Changes snapshot.
    func enumerateWindows(skipIcons: Bool = false) -> [Bevel_Helper_V1_TaskbarWindow] {
        let pass = beginPass(forReconcile: false)
        var windows = listWindows(pass, skipIcons: skipIcons)
        reportResolution(pass, forReconcile: false)
        // Append the app-presence entries (bevel-ww71) so ListWindows + the Changes snapshot carry
        // windowless-running apps too. The 500ms reconcile keeps `appStore` current — but the FIRST
        // reconcile runs in a Task started at init, and the core's seed ListWindows routinely beats it
        // (AX correlation across every app is slow at boot). Reading the still-empty store then shipped a
        // snapshot with NO windowless apps, and the first reconcile diffed them against that empty store
        // as OPENED — so every one of them grew in on the taskbar as "new", seconds after boot (bevel-p7ia).
        // Compute them here instead and seed the store, so the snapshot is complete and the first
        // reconcile sees them as already present.
        let primedApps: [Bevel_Helper_V1_TaskbarWindow]? = stateLock.withLock {
            appStorePrimed ? Array(appStore.values) : nil
        }
        var appWindows: [Bevel_Helper_V1_TaskbarWindow]
        if let primedApps {
            appWindows = primedApps
        } else {
            let fresh = computeAppPresence(windowPIDs: Set(windows.map { $0.pid }), runningApps: pass.runningApps)
            stateLock.withLock {
                if !appStorePrimed {
                    appStore = fresh
                    appStorePrimed = true
                }
            }
            appWindows = Array(fresh.values)
        }
        if skipIcons {
            for i in 0..<appWindows.count {
                appWindows[i].appIconPng = Data()
            }
        }
        windows.append(contentsOf: appWindows)
        return windows
    }

    // MARK: - App icon

    /// Return the app-icon PNG for a bundle id, rendering it once and caching the
    /// result. The slow disk render happens outside `iconCacheLock`.
    private func cachedAppIconPNG(bundleID: String) -> Data {
        if bundleID.isEmpty { return Data() }
        iconCacheLock.lock()
        if let cached = iconCache[bundleID] {
            iconCacheLock.unlock()
            return cached
        }
        iconCacheLock.unlock()

        let png = appIconPNG(bundleID: bundleID)
        iconCacheLock.lock()
        iconCache[bundleID] = png
        iconCacheLock.unlock()
        return png
    }

    /// Loads the owning app's icon and returns it as PNG bytes, or empty Data on failure.
    private func appIconPNG(bundleID: String) -> Data {
        guard let appPath = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID)?.path else {
            return Data()
        }
        let icon = NSWorkspace.shared.icon(forFile: appPath)

        // Render into a fixed 64x64 bitmap. NSImage.tiffRepresentation ignores the logical `size` and
        // emits the icon's LARGEST native representation (often 512x512 → hundreds of KB); with one icon
        // per window that pushes the aggregated ListWindows reply past gRPC's 4 MB limit → ResourceExhausted.
        // 64x64 is the sweet spot: the taskbar button is 16pt = 32px on a 2x display (48px on 3x), so 64
        // gives a crisp source with headroom (downscaled, never upscaled — 16px looked blocky on Retina),
        // yet each PNG is only ~4-8 KB and icons are cached per bundle id, so the aggregate stays tiny.
        return renderIconPNG(icon, pixels: 64, points: 64)
    }

    // MARK: - AXUIElement correlation

    /// Build a `[CGWindowID: AXUIElement]` map for the given PIDs using
    /// `_AXUIElementGetWindow`, with a frame-comparison fallback.
    ///
    /// The fallback is load-bearing: `_AXUIElementGetWindow` does NOT resolve a
    /// CGWindowID for every AX window. Finder's folder/browser windows are the known
    /// offender — the SPI returns a non-success/zero id for them, so without a fallback
    /// they never enter `axMap`. `describe()` then sees `hasAX=false`, cannot read the
    /// window's AXTitle (the folder name), finds `kCGWindowName` empty (needs Screen
    /// Recording), and drops the window at the no-title gate — no taskbar button ever
    /// appears (bevel-3rs). The fallback matches such an AX window to a same-PID CG
    /// window by frame so it lands in `axMap` keyed by its real CGWindowID, letting the
    /// existing AX-title fallback fill in the folder name. Restricting to the same PID
    /// (and rejecting zero-area AX frames) keeps this from mis-correlating phantom junk.
    ///
    /// `entries` are the CGWindowList records the caller already fetched — passed in so
    /// the fallback has the CGWindowID↔frame candidates without a second CG query.
    /// Also returns the PIDs whose AX tree ANSWERED the window query (bevel-rozb).
    /// An answering app lists every window it owns on the current Space — including minimized and
    /// Cmd-H hidden ones — so an off-screen window of that app missing from its list is closed, not
    /// hidden. Only apps whose AX cannot answer (Electron with the AX API off, a wedged app) leave
    /// that question to the time-based `OffscreenWindowTracker`.
    private func correlateAXElementsReportingAnswered(
        forPIDs pids: Set<pid_t>,
        entries: [[String: Any]]
    ) -> (map: [CGWindowID: AXUIElement], answered: Set<pid_t>) {
        var map: [CGWindowID: AXUIElement] = [:]
        // Always equal to Set(map.keys): maintained on every insert instead of rebuilt per fallback.
        var claimed = Set<CGWindowID>()
        var answered = Set<pid_t>()

        // Group CG candidates by owner PID for the frame-comparison fallback. Only same-PID
        // windows are compared so identical frames across different apps can't cross-correlate.
        var cgByPID: [pid_t: [(cgID: CGWindowID, frame: CGRect)]] = [:]
        for entry in entries {
            guard let cgID = entry[kCGWindowNumber as String] as? CGWindowID,
                  let pid = entry[kCGWindowOwnerPID as String] as? pid_t else { continue }
            cgByPID[pid, default: []].append((cgID: cgID, frame: cgWindowFrame(entry)))
        }

        for pid in pids {
            let axApp = AXUIElementCreateApplication(pid)
            _ = _AXUIElementSetMessagingTimeout(axApp, 1.0)

            var axWindows: CFTypeRef?
            let result = AXUIElementCopyAttributeValue(axApp, kAXWindowsAttribute as CFString, &axWindows)
            guard result == .success, let windowList = axWindows as? [AXUIElement] else {
                // No window identity for this app: Electron builds can answer kAXErrorAPIDisabled
                // (-25211) for their whole AX tree, and AX never lists other-Space windows. Its
                // windows stay listed from CGWindowList; focus falls back via `FocusResolver` and
                // activation goes through the WindowServer (`ActivationPlan`).
                dbg("correlate pid=\(pid) AXWindows unavailable (\(result.rawValue)) — \(cgByPID[pid]?.count ?? 0) CG window(s) stay AX-less")
                continue
            }
            answered.insert(pid)

            var mapped = 0
            var viaFrame = 0
            var unmapped = 0
            for axWin in windowList {
                var cgId: CGWindowID = 0
                let mapResult = _AXUIElementGetWindow(axWin, &cgId)
                if mapResult == .success, cgId != 0 {
                    map[cgId] = axWin
                    claimed.insert(cgId)
                    mapped += 1
                    continue
                }
                // SPI could not resolve the CGWindowID (observed for Finder folder windows).
                // Recover the correlation by frame so the window still gets an AX title.
                if let candidates = cgByPID[pid],
                   let axFrame = axWindowFrame(axWin),
                   let matched = frameMatchedCGID(
                       axFrame: axFrame,
                       candidates: candidates,
                       claimed: claimed
                   ) {
                    map[matched] = axWin
                    claimed.insert(matched)
                    viaFrame += 1
                } else {
                    unmapped += 1
                }
            }
            // Correlation outcome per app. Worth a line even on success: an AX window that maps to no
            // CGWindowID is invisible in the drop log (the CG entry is simply never AX-correlated and
            // dies at the no-title gate), which makes "my window is missing" undiagnosable. A run where
            // mappedBySPI is 0 for EVERY app means AX itself is not answering this process — the
            // signature of a client without a real Accessibility grant, not of a misbehaving app.
            if mapped > 0 || viaFrame > 0 || unmapped > 0 {
                dbg("correlate pid=\(pid) axWindows=\(windowList.count) bySPI=\(mapped) byFrame=\(viaFrame) unmapped=\(unmapped)")
            }
        }

        return (map, answered)
    }

    private func cgWindowFrame(_ entry: [String: Any]) -> CGRect {
        let bounds = entry[kCGWindowBounds as String] as? NSDictionary
        return CGRect(
            x: (bounds?["X"] as? CGFloat) ?? 0,
            y: (bounds?["Y"] as? CGFloat) ?? 0,
            width: (bounds?["Width"] as? CGFloat) ?? 0,
            height: (bounds?["Height"] as? CGFloat) ?? 0
        )
    }

    /// Read an AX window's on-screen frame (top-left origin, global screen coordinates —
    /// the SAME coordinate space as `kCGWindowBounds`, so the two are directly comparable).
    /// Returns nil if either attribute is missing or is not a well-formed `AXValue`.
    private func axWindowFrame(_ axWin: AXUIElement) -> CGRect? {
        var posVal: CFTypeRef?
        var sizeVal: CFTypeRef?
        guard AXUIElementCopyAttributeValue(axWin, kAXPositionAttribute as CFString, &posVal) == .success,
              AXUIElementCopyAttributeValue(axWin, kAXSizeAttribute as CFString, &sizeVal) == .success,
              let posVal, CFGetTypeID(posVal) == AXValueGetTypeID(),
              let sizeVal, CFGetTypeID(sizeVal) == AXValueGetTypeID()
        else { return nil }
        var pt = CGPoint.zero
        var sz = CGSize.zero
        AXValueGetValue(posVal as! AXValue, .cgPoint, &pt)
        AXValueGetValue(sizeVal as! AXValue, .cgSize, &sz)
        return CGRect(origin: pt, size: sz)
    }

    /// Frame-comparison correlation core. Given an AX window's frame and the same-PID CG
    /// candidate windows, return the CGWindowID of the first not-yet-claimed CG window whose
    /// frame matches within a small tolerance. A zero-area AX frame never matches: it cannot
    /// disambiguate and would otherwise latch onto the title-less phantom strips the no-title
    /// gate exists to reject — so junk stays out of `axMap`. Pure and deterministic; internal
    /// for focused unit coverage via `@testable import BevelHelper`.
    func frameMatchedCGID(
        axFrame: CGRect,
        candidates: [(cgID: CGWindowID, frame: CGRect)],
        claimed: Set<CGWindowID>
    ) -> CGWindowID? {
        guard axFrame.width > 0, axFrame.height > 0 else { return nil }
        let tolerance: CGFloat = 2.0
        for cand in candidates where !claimed.contains(cand.cgID) {
            if abs(cand.frame.origin.x - axFrame.origin.x) <= tolerance,
               abs(cand.frame.origin.y - axFrame.origin.y) <= tolerance,
               abs(cand.frame.width - axFrame.width) <= tolerance,
               abs(cand.frame.height - axFrame.height) <= tolerance {
                return cand.cgID
            }
        }
        return nil
    }

    /// The AX element of ONE window that the user acts on. Stricter than the correlation for the list:
    /// a wrong guess here closes the wrong window, so an ambiguous match gives nil.
    private func axElement(of cgID: CGWindowID, pid: pid_t, entries: [[String: Any]]) -> AXUIElement? {
        let axApp = AXUIElementCreateApplication(pid)
        _ = _AXUIElementSetMessagingTimeout(axApp, 1.0)
        var axWindows: CFTypeRef?
        guard AXUIElementCopyAttributeValue(axApp, kAXWindowsAttribute as CFString, &axWindows) == .success,
              let windowList = axWindows as? [AXUIElement] else { return nil }

        var identified = Set<CGWindowID>()
        var unidentified: [AXUIElement] = []
        for axWin in windowList {
            var id: CGWindowID = 0
            if _AXUIElementGetWindow(axWin, &id) == .success, id != 0 {
                if id == cgID { return axWin }
                identified.insert(id)
            } else {
                unidentified.append(axWin)
            }
        }

        let frames: [(cgID: CGWindowID, frame: CGRect)] = entries.compactMap { entry in
            guard let id = entry[kCGWindowNumber as String] as? CGWindowID, !identified.contains(id) else { return nil }
            return (cgID: id, frame: cgWindowFrame(entry))
        }
        guard let target = frames.first(where: { $0.cgID == cgID }) else { return nil }
        let sameFrameCount = frames.filter {
            frameMatchedCGID(axFrame: target.frame, candidates: [$0], claimed: []) != nil
        }.count
        let matches = unidentified.filter { axWin in
            guard let frame = axWindowFrame(axWin) else { return false }
            return frameMatchedCGID(axFrame: frame, candidates: [target], claimed: []) != nil
        }
        let titles = matches.map { axWin -> String in
            var title: CFTypeRef?
            _ = AXUIElementCopyAttributeValue(axWin, kAXTitleAttribute as CFString, &title)
            return title as? String ?? ""
        }
        // The title that the taskbar shows, so the one that the user chose by.
        let wanted = stateLock.withLock { windowStore[cgID]?.title } ?? ""
        return Self.pickSameFrameWindow(titles: titles, sameFrameCount: sameFrameCount, wanted: wanted).map { matches[$0] }
    }

    /// Which of the AX windows at the wanted window's frame is the wanted one. `sameFrameCount` is how many
    /// CG windows are at that frame. The frame is enough only when there is one of each; else the title must
    /// single one out.
    static func pickSameFrameWindow(titles: [String], sameFrameCount: Int, wanted: String) -> Int? {
        if titles.count == 1 && sameFrameCount == 1 { return 0 }
        guard !wanted.isEmpty else { return nil }
        let hits = titles.indices.filter { titles[$0] == wanted }
        return hits.count == 1 ? hits[0] : nil
    }

    // MARK: - Window control actions

    /// Resolve a CGWindowID to a `WindowTarget`: owning PID (always), window-level AXUIElement (best-effort),
    /// and whether the window lives on another Space.
    /// Some apps (notably Apple Music) expose no correlated AX window element, so callers that only
    /// need to bring the app forward must not hard-fail on a missing window element.
    private func resolveWindow(windowID: String) throws -> WindowTarget {
        guard let cgID = CGWindowID(windowID) else {
            throw RPCError(code: .invalidArgument, message: "Invalid window_id: \(windowID)")
        }
        // `.optionAll` (not just on-screen) so a MINIMIZED window can still be resolved — otherwise
        // Restore/Activate on a minimized window would fail with "not found" (bevel-m2.3).
        let entries = layer0Entries(options: .optionAll)
        guard let entry = entries.first(where: {
            ($0[kCGWindowNumber as String] as? CGWindowID) == cgID
        }), let pid = entry[kCGWindowOwnerPID as String] as? pid_t else {
            throw RPCError(code: .notFound, message: "Window \(windowID) not found")
        }
        let siblings = entries.filter { ($0[kCGWindowOwnerPID as String] as? pid_t) == pid }
        return WindowTarget(
            pid: pid, cgID: cgID, axWin: axElement(of: cgID, pid: pid, entries: siblings),
            isOnOtherSpace: SpaceContext.capture().isOnOtherSpace(cgID)
        )
    }

    /// The window-level AX element, required by callers that act ON the window itself (minimize,
    /// restore, close). Throws when it can't be correlated — those actions have no app-level fallback.
    private func axWindow(for windowID: String) throws -> AXUIElement {
        guard let axWin = try resolveWindow(windowID: windowID).axWin else {
            throw RPCError(code: .notFound, message: "AXUIElement for window \(windowID) not available")
        }
        return axWin
    }

    /// Distinguish `.invalidUIElement` from `.cannotComplete` — the former
    /// means the window no longer exists, the latter is a transient failure.
    func axErrorToRPC(_ error: AXError, windowID: String) -> RPCError {
        switch error {
        case .invalidUIElement:
            return RPCError(code: .notFound, message: "Window \(windowID) no longer exists")
        case .cannotComplete:
            return RPCError(code: .unavailable, message: "Request for window \(windowID) cannot be completed right now")
        default:
            return RPCError(code: .internalError, message: "AX error \(error.rawValue) for window \(windowID)")
        }
    }

    func activateWindow(windowID: String) throws {
        // App-presence entry (bevel-ww71): windowID is "app:<bundle>", there's no window to resolve.
        // Activating the app IS the reopen — macOS fires applicationShouldHandleReopen, which makes a
        // window (the app then flows in as a normal window button and the presence entry drops).
        if windowID.hasPrefix("app:") {
            let bundle = String(windowID.dropFirst("app:".count))
            let app = NSWorkspace.shared.runningApplications.first {
                $0.bundleIdentifier == bundle && $0.activationPolicy == .regular
            }
            guard let app else {
                throw RPCError(code: .notFound, message: "app-presence target not running: \(bundle)")
            }
            let appElement = AXUIElementCreateApplication(app.processIdentifier)
            _ = _AXUIElementSetMessagingTimeout(appElement, 1.0)   // R18: never block on a hung target
            AXUIElementSetAttributeValue(appElement, kAXFrontmostAttribute as CFString, kCFBooleanTrue)
            app.activate()
            return
        }

        let target = try resolveWindow(windowID: windowID)
        performActivation(target)
    }

    /// De-miniaturize (only if minimized) THEN activate, as one op (bevel-nxic). Collapsing the taskbar's
    /// old Restore-then-Activate two-RPC dance removes the round-trip gap where the second call could
    /// `AXRaise` before the window finished materializing and land it mid-stack. Clearing `kAXMinimized`
    /// kicks off the de-miniaturize; `WindowActivator` then runs the activation ladder (see `ActivationPlan`),
    /// raising the window LAST so the clicked window reliably ends frontmost.
    func restoreAndActivate(windowID: String) throws {
        // App-presence entry ("app:<bundle>"): no window — activating the app IS the reopen (shared path).
        if windowID.hasPrefix("app:") {
            try activateWindow(windowID: windowID)
            return
        }

        let target = try resolveWindow(windowID: windowID)
        // Best-effort de-miniaturize: a non-minimized window no-ops here and still activates below.
        if let axWin = target.axWin {
            AXUIElementSetAttributeValue(axWin, kAXMinimizedAttribute as CFString, false as CFTypeRef)
        }
        performActivation(target)
    }

    /// Run the activation ladder with activate-focus broadcasts suppressed, then pin focus to
    /// `target.cgID` so a mid-ladder sibling AX report cannot win the pressed state.
    private func performActivation(_ target: WindowTarget) {
        stateLock.lock()
        suppressActivateFocusBroadcast = true
        stateLock.unlock()
        defer {
            stateLock.lock()
            suppressActivateFocusBroadcast = false
            stateLock.unlock()
        }
        WindowActivator.perform(target)
        broadcastPinnedFocus(target)
    }

    /// Emit `.focused` for the window the taskbar asked to activate — not whatever AX still
    /// reports as focused mid-ladder (Jump sibling on another Space).
    private func broadcastPinnedFocus(_ target: WindowTarget) {
        if let axWin = target.axWin, let (change, fromAX) = focusedWindowChange(cgID: target.cgID, element: axWin) {
            dbg("activate-focus-pin pid=\(target.pid) cg=\(target.cgID) '\(change.window.appName)' title='\(change.window.title)'")
            broadcast(change, announcedFromAX: fromAX ? target.cgID : nil)
            return
        }
        stateLock.lock()
        let stored = windowStore[target.cgID]
        stateLock.unlock()
        guard var stored else {
            dbg("activate-focus-pin pid=\(target.pid) cg=\(target.cgID) skipped=no-descriptor")
            return
        }
        stored.isFocused = true
        var change = Bevel_Helper_V1_WindowChange()
        change.kind = .focused
        change.window = stored
        dbg("activate-focus-pin pid=\(target.pid) cg=\(target.cgID) '\(stored.appName)' title='\(stored.title)' via=store")
        broadcast(change)
    }

    /// Quit (or force-quit) every running instance of an app by bundle id (bevel-ww71). Graceful
    /// `terminate()` posts the standard quit (apps may prompt to save); `forceTerminate()` is the
    /// SIGKILL-equivalent "Force Quit". Returns true if at least one instance was asked to quit.
    func terminateApp(bundleID: String, force: Bool) -> Bool {
        let apps = NSWorkspace.shared.runningApplications.filter { $0.bundleIdentifier == bundleID }
        var any = false
        for app in apps {
            let quit = force ? app.forceTerminate() : app.terminate()
            any = any || quit
        }
        return any
    }

    /// Well-known system bundle ids the shell must never hide (bevel-d2j9 review): hiding the Dock,
    /// Finder, SystemUIServer or Control Center takes the whole desktop chrome down with the app.
    private static let hideDenylist: Set<String> = [
        "com.apple.dock",
        "com.apple.finder",
        "com.apple.systemuiserver",
        "com.apple.controlcenter",
    ]

    /// Hide the whole app (bevel-d2j9): NSRunningApplication.hide() — the Cmd-H equivalent. The app
    /// keeps running with no visible windows; unlike terminate() it never prompts to save.
    /// Only `.regular` (Dock) apps are hidden — the same activation-policy gate the window enumeration
    /// uses — and the denylisted system agents above are never touched.
    /// Returns false when no hideable running app matches the bundle id.
    func hideApp(bundleID: String) -> Bool {
        let apps = NSWorkspace.shared.runningApplications.filter {
            $0.bundleIdentifier == bundleID
                && $0.activationPolicy == .regular
                && !Self.hideDenylist.contains(bundleID)
        }
        var any = false
        for app in apps {
            // Attempt hide() on EVERY match — several processes can share one bundle id, and
            // `any = any || app.hide()` would short-circuit and skip the rest after the first success.
            let did = app.hide()
            any = did || any
        }
        return any
    }

    /// Every Mission Control Space on every display (bevel-44vg): private SkyLight only. Empty when
    /// the symbols are missing — the caller then offers no "Move to Space" submenu at all.
    /// `windowID` (may be empty) only feeds the reply's window_space_id via the ListSpaces handler.
    func listSpaces(windowID: String = "") -> [Bevel_Helper_V1_SpaceInfo] {
        SkyLight.managedSpaces().map { space in
            var info = Bevel_Helper_V1_SpaceInfo()
            info.id = UInt64(space.id)
            info.type = Int32(space.type)
            info.name = space.name
            info.displayUuid = space.displayUUID
            info.isCurrent = space.isCurrent
            return info
        }
    }

    /// Move a window onto another Space (bevel-44vg SPIKE): `CGSMoveWindowsToManagedSpace` via
    /// SkyLight. The window is re-parented — it leaves its current Space and appears on the target
    /// one — without switching any display. Returns false (window untouched) when the private
    /// symbol is missing or the WindowServer call refuses; throws notFound/invalidArgument for a
    /// window id that no longer resolves, same as the other window verbs.
    ///
    /// Guards (bevel-44vg review): `spaceID` goes through `Int(exactly:)` — a plain `Int(...)`
    /// traps on a value ≥ 2^63 — and is validated against the ids `managedSpaces()` actually
    /// reports, so a bogus id is invalidArgument instead of a WindowServer refusal; and when
    /// `ownerPID` is non-zero it must match the resolved entry's `kCGWindowOwnerPID`, so a
    /// recycled window id (the number now belongs to a different process) is never moved.
    func moveWindowToSpace(windowID: String, spaceID: UInt64, ownerPID: Int32 = 0) throws -> Bool {
        guard let spaceID = Int(exactly: spaceID) else {
            throw RPCError(code: .invalidArgument, message: "Invalid space_id: \(spaceID)")
        }
        let target = try resolveWindow(windowID: windowID)
        if ownerPID != 0, target.pid != ownerPID {
            // The window number was recycled since the caller enumerated it — moving "it"
            // would move the wrong window entirely.
            return false
        }
        guard SkyLight.managedSpaces().contains(where: { $0.id == spaceID }) else {
            throw RPCError(code: .invalidArgument, message: "Unknown space_id: \(spaceID)")
        }
        return SkyLight.moveWindowToSpace(cgID: target.cgID, spaceID: spaceID)
    }

    func minimizeWindow(windowID: String) throws {
        let axWin = try axWindow(for: windowID)
        let result = AXUIElementSetAttributeValue(axWin, kAXMinimizedAttribute as CFString, true as CFTypeRef)
        guard result == .success else {
            throw axErrorToRPC(result, windowID: windowID)
        }
    }

    func restoreWindow(windowID: String) throws {
        let axWin = try axWindow(for: windowID)
        let result = AXUIElementSetAttributeValue(axWin, kAXMinimizedAttribute as CFString, false as CFTypeRef)
        guard result == .success else {
            throw axErrorToRPC(result, windowID: windowID)
        }
    }

    func closeWindow(windowID: String) throws {
        let axWin = try axWindow(for: windowID)
        // Find the close button and press it (kAXCloseAction is not a standard constant).
        var closeButton: CFTypeRef?
        let attrResult = AXUIElementCopyAttributeValue(
            axWin, kAXCloseButtonAttribute as CFString, &closeButton)
        // Verify the CFTypeID before casting — a hostile AX server could return a
        // non-AXUIElement CFType, and a force cast would crash the whole helper.
        guard attrResult == .success, let button = closeButton,
              CFGetTypeID(button) == AXUIElementGetTypeID() else {
            throw RPCError(code: .internalError,
                           message: "Close button not found for window \(windowID)")
        }
        let result = AXUIElementPerformAction(button as! AXUIElement, kAXPressAction as CFString)
        guard result == .success else {
            throw axErrorToRPC(result, windowID: windowID)
        }
    }

    /// Zoom a window (bevel-kpkx): the green-button zoom. Find the window's AXZoomButton
    /// (the macOS "zoom" caption button) and press it — the window toggles between its user
    /// state and the zoomed state, exactly as if the user had clicked the green button.
    /// Same CFTypeID verification as closeWindow: a hostile AX server could return a
    /// non-AXUIElement CFType, and a force cast would crash the whole helper.
    /// A MINIMIZED window is de-miniaturized first (kAXMinimized=false, as restoreAndActivate
    /// does) — the macOS twin of the Windows SW_RESTORE-if-iconic before SW_MAXIMIZE — so the
    /// zoom press lands on a real window, not one parked in the Dock.
    func zoomWindow(windowID: String) throws {
        let axWin = try axWindow(for: windowID)
        // R18: bound the AX round-trips on BOTH elements — a hung/slow target must not stall
        // the caller (same 1.0s cap as axElement / activateWindow / broadcastFocusForApp).
        _ = _AXUIElementSetMessagingTimeout(axWin, 1.0)
        // Best-effort de-miniaturize first: a non-minimized window no-ops here.
        AXUIElementSetAttributeValue(axWin, kAXMinimizedAttribute as CFString, false as CFTypeRef)
        var zoomButton: CFTypeRef?
        let attrResult = AXUIElementCopyAttributeValue(
            axWin, kAXZoomButtonAttribute as CFString, &zoomButton)
        guard attrResult == .success, let button = zoomButton,
              CFGetTypeID(button) == AXUIElementGetTypeID() else {
            // A missing/unreadable zoom button is a precondition problem, not an internal error:
            // attributeUnsupported/noValue = this window exposes no zoom button to press;
            // cannotComplete = transient AX failure. (.internalError stays for the
            // hostile-CFType case where the attribute read "succeeded" with a wrong type.)
            switch attrResult {
            case .attributeUnsupported, .noValue:
                throw RPCError(code: .failedPrecondition,
                               message: "Window \(windowID) has no zoom button")
            case .cannotComplete:
                throw RPCError(code: .unavailable,
                               message: "Zoom button for window \(windowID) cannot be read right now")
            default:
                throw RPCError(code: .internalError,
                               message: "Zoom button not found for window \(windowID)")
            }
        }
        let zoomButtonAX = button as! AXUIElement
        _ = _AXUIElementSetMessagingTimeout(zoomButtonAX, 1.0)
        let result = AXUIElementPerformAction(zoomButtonAX, kAXPressAction as CFString)
        guard result == .success else {
            throw axErrorToRPC(result, windowID: windowID)
        }
    }

    /// Reposition/resize a window to an absolute target rect (device pixels, AppKit
    /// bottom-left origin) via AXPosition + AXSize.
    ///
    /// With `expected`, a compare-and-set (bevel-tm1n): the window's LIVE AX frame must still match
    /// (`FrameGuard`), else FAILED_PRECONDITION and nothing moves. The caller's snapshot was stale.
    func repositionWindow(windowID: String, target: Bevel_Helper_V1_PixelRect,
                          expected: Bevel_Helper_V1_PixelRect? = nil) throws {
        let axWin = try axWindow(for: windowID)

        if let expected {
            let want = CGRect(x: Int(expected.x), y: Int(expected.y), width: Int(expected.width), height: Int(expected.height))
            guard let live = axWindowFrame(axWin), FrameGuard.matches(live: live, expected: want) else {
                throw RPCError(code: .failedPrecondition,
                               message: "Window \(windowID) is no longer at the frame the reposition was computed from")
            }
        }

        var point = CGPoint(x: CGFloat(target.x), y: CGFloat(target.y))
        guard let posValue = AXValueCreate(.cgPoint, &point) else {
            throw RPCError(code: .internalError,
                           message: "Failed to create AX position value for \(windowID)")
        }
        let posResult = AXUIElementSetAttributeValue(
            axWin, kAXPositionAttribute as CFString, posValue)
        guard posResult == .success else {
            throw axErrorToRPC(posResult, windowID: windowID)
        }

        var size = CGSize(width: CGFloat(target.width), height: CGFloat(target.height))
        guard let sizeValue = AXValueCreate(.cgSize, &size) else {
            throw RPCError(code: .internalError,
                           message: "Failed to create AX size value for \(windowID)")
        }
        let sizeResult = AXUIElementSetAttributeValue(
            axWin, kAXSizeAttribute as CFString, sizeValue)
        guard sizeResult == .success else {
            throw axErrorToRPC(sizeResult, windowID: windowID)
        }
    }

    // MARK: - Change stream subscribers

    private func addSubscriber(_ writer: RPCWriter<Bevel_Helper_V1_WindowChange>) -> UUID {
        let id = UUID()
        stateLock.lock()
        subscribers[id] = writer
        stateLock.unlock()
        return id
    }

    private func removeSubscriber(_ id: UUID) {
        stateLock.lock()
        subscribers.removeValue(forKey: id)
        stateLock.unlock()
    }

    private func finishAllSubscribers() {
        stateLock.lock()
        subscribers.removeAll()
        stateLock.unlock()
    }

    /// Broadcast a `WindowChange` to all active Changes subscribers.
    /// Copies the subscriber set under the lock, then serializes every write on
    /// `writeQueue` (gRPC writers are not concurrent-safe). Each async write is
    /// bridged back to the serial queue via a semaphore so the next write does not
    /// start until the current one finishes — the actual serialization the previous
    /// fire-and-forget `Task` never provided. `.async` (not `.sync`) is used so a
    /// caller already running on `writeQueue` could never deadlock.
    private func broadcast(_ change: Bevel_Helper_V1_WindowChange) {
        stateLock.lock()
        let active = subscribers
        stateLock.unlock()
        guard !active.isEmpty else { return }
        for (id, writer) in active {
            writeQueue.async { [weak self] in
                let done = DispatchSemaphore(value: 0)
                // The write is async; run it on the cooperative pool and block this
                // serial-queue slot until it completes so writes stay strictly ordered.
                // A write throws once the client is gone — drop its dead writer so the
                // subscriber set does not grow without bound.
                Task { [writer] in
                    do {
                        try await writer.write(change)
                    } catch {
                        self?.removeSubscriber(id)
                    }
                    done.signal()
                }
                // BOUNDED wait: a subscriber that stalls without throwing (suspended client,
                // exhausted HTTP/2 flow control) would otherwise park this serial-queue slot
                // forever and wedge every future broadcast for every subscriber (review:
                // reliability+adversarial, validated). A client that cannot drain one write in
                // 5s is evicted like a dead one — the C# side resubscribes on stream loss.
                if done.wait(timeout: .now() + 5) == .timedOut {
                    self?.removeSubscriber(id)
                }
            }
        }
    }

    // MARK: - AXObserver management

    /// Enqueue an AX event into the change stream. Called from the global C callback.
    func enqueueAXEvent(observer: AXObserver, element: AXUIElement, notification: CFString) {
        let notifStr = notification as String
        guard let kind = axNotificationToChangeKind(notifStr) else { return }

        // Resolve the CGWindowID. App-level notifications (focus changed) arrive on the
        // application AX element, not the focused window — map through kAXFocusedWindow.
        var cgID: CGWindowID = 0
        var elementForBuild = element
        if _AXUIElementGetWindow(element, &cgID) != .success || cgID == 0 {
            if notifStr == kAXFocusedWindowChangedNotification as String {
                var focused: CFTypeRef?
                if AXUIElementCopyAttributeValue(element, kAXFocusedWindowAttribute as CFString, &focused) == .success,
                   let focusedElem = focused,
                   CFGetTypeID(focusedElem) == AXUIElementGetTypeID() {
                    elementForBuild = focusedElem as! AXUIElement
                    _ = _AXUIElementGetWindow(elementForBuild, &cgID)
                }
            }
            if cgID == 0 { return }
        }

        // Apply the SAME app-eligibility gate the snapshot path (`describe`) uses: only apps with a
        // regular activation policy own taskbar windows. The AX-observer stream otherwise broadcasts
        // an `.opened`/change for EVERY window an observed app creates — including the tooltip/menu
        // popups our OWN `.accessory` shell chrome (taskbar, desktop) spawns on hover. Those are a
        // flood of empty-title 'Avalonia Application' windows that `describe` correctly drops
        // (activationPolicy != .regular), so without this guard the two paths disagree: the event
        // stream registers each popup as a phantom taskbar button (shifting the bar and dismissing
        // the very tooltip) until the 2s snapshot reconcile prunes it (bevel-nji follow-up).
        var eventPID: pid_t = 0
        if AXUIElementGetPid(elementForBuild, &eventPID) == .success,
           let app = NSRunningApplication(processIdentifier: eventPID),
           app.activationPolicy != .regular {
            return
        }

        // Build a TaskbarWindow for this CGWindowID from the current store.
        stateLock.lock()
        let win = windowStore[cgID]
        stateLock.unlock()

        var change = Bevel_Helper_V1_WindowChange()
        change.kind = kind

        if let win {
            var updated = win
            // Refresh mutable fields for the notification type.
            switch kind {
            case .minimized:
                updated.isMinimized = true
            case .deminimized:
                updated.isMinimized = false
            case .titleChanged:
                // Try to read the current title from AX.
                var title: CFTypeRef?
                if AXUIElementCopyAttributeValue(elementForBuild, kAXTitleAttribute as CFString, &title) == .success,
                   let titleStr = title as? String {
                    updated.title = titleStr
                }
            case .focused:
                updated.isFocused = true
            case .moved:
                break
            default:
                break
            }
            change.window = updated
        } else {
            // Window not in store — try to build a descriptor from element.
            if var fresh = buildTaskbarWindowFromAX(element: elementForBuild, cgID: cgID) {
                if kind == .focused { fresh.isFocused = true }
                change.window = fresh
                broadcast(change, announcedFromAX: cgID)
                return
            }
        }

        broadcast(change)
    }

    /// Broadcast a `.focused` change for the currently-focused window of `pid`, driven by the
    /// NSWorkspace app-activation hook. Mirrors the `.focused` handling in `enqueueAXEvent`: prefer
    /// the enumerated `windowStore` descriptor (already fully filtered), else best-effort build one
    /// through the eligibility-gated `buildTaskbarWindowFromAX`. Only real Dock apps own taskbar
    /// focus — our own `.accessory` shell chrome activating (taskbar/desktop) must not reset it.
    private func broadcastFocusForApp(pid: pid_t) {
        // Mid-ladder suppress: Activate/RestoreAndActivate pin focus explicitly after perform.
        if stateLock.withLock({ suppressActivateFocusBroadcast }) {
            dbg("activate-focus drop pid=\(pid) reason=suppressed-during-activate")
            return
        }

        guard let app = NSRunningApplication(processIdentifier: pid),
              app.activationPolicy == .regular else { return }

        let axApp = AXUIElementCreateApplication(pid)
        // Bound the AX round-trip: a hung/slow app must not stall the shared AX run-loop thread.
        _ = _AXUIElementSetMessagingTimeout(axApp, 1.0)

        var focused: CFTypeRef?
        let answer = AXUIElementCopyAttributeValue(axApp, kAXFocusedWindowAttribute as CFString, &focused)
        if answer == .noValue, app.bundleIdentifier == "com.apple.finder" {
            // Finder in front without a window is the desktop. A focus change without a window says so.
            // Only Finder: other apps can briefly have no focused window while they come forward.
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .focused
            broadcast(change)
            return
        }
        guard answer == .success,
              let focusedElem = focused,
              CFGetTypeID(focusedElem) == AXUIElementGetTypeID() else { return }
        let focusedAX = focusedElem as! AXUIElement

        var cgID: CGWindowID = 0
        guard _AXUIElementGetWindow(focusedAX, &cgID) == .success, cgID != 0 else { return }

        guard let (change, fromAX) = focusedWindowChange(cgID: cgID, element: focusedAX) else { return }
        dbg("activate-focus pid=\(pid) cg=\(cgID) '\(change.window.appName)' title='\(change.window.title)'")
        broadcast(change, announcedFromAX: fromAX ? cgID : nil)
    }

    /// Build a `.focused` WindowChange for `cgID`, preferring the enumerated `windowStore`
    /// descriptor (already fully filtered) and falling back to an eligibility-gated
    /// `buildTaskbarWindowFromAX`. Shared by the app-activation hook and any caller that has
    /// already resolved the focused window's `(cgID, element)`. Returns nil when the window is
    /// ineligible — nothing to broadcast.
    private func focusedWindowChange(cgID: CGWindowID, element: AXUIElement) -> (change: Bevel_Helper_V1_WindowChange, fromAX: Bool)? {
        stateLock.lock()
        let stored = windowStore[cgID]
        stateLock.unlock()

        var change = Bevel_Helper_V1_WindowChange()
        change.kind = .focused
        if let stored {
            var updated = stored
            updated.isFocused = true
            change.window = updated
            return (change, false)
        } else if var fresh = buildTaskbarWindowFromAX(element: element, cgID: cgID) {
            fresh.isFocused = true
            change.window = fresh
            return (change, true)
        } else {
            return nil
        }
    }

    /// Broadcast a change whose window was built from AX rather than taken from `windowStore` (pass nil
    /// when it came from the store). The snapshot must later confirm such a window or take it back
    /// (`FastPathLedger`, bevel-bg5o). It is recorded AFTER the broadcast is queued: recording first let a
    /// reconcile that settled in between queue its take-back CLOSED ahead of this OPENED, and the late
    /// OPENED then left exactly the ghost the ledger exists to prevent. Recording after costs at most one
    /// extra pass before a take-back.
    private func broadcast(_ change: Bevel_Helper_V1_WindowChange, announcedFromAX cgID: CGWindowID?) {
        broadcast(change)
        guard let cgID else { return }
        stateLock.withLock { fastPathLedger.note(cgID, generation: passGeneration) }
    }

    /// Build a minimal TaskbarWindow from an AXUIElement + CGWindowID.
    private func buildTaskbarWindowFromAX(element: AXUIElement, cgID: CGWindowID) -> Bevel_Helper_V1_TaskbarWindow? {
        var win = Bevel_Helper_V1_TaskbarWindow()
        win.windowID = String(cgID)

        var pid: pid_t = 0
        guard AXUIElementGetPid(element, &pid) == .success else { return nil }
        win.pid = Int32(pid)

        if let app = NSRunningApplication(processIdentifier: pid) {
            win.appName = app.localizedName ?? ""
            win.appBundleID = app.bundleIdentifier ?? ""
            win.appBundlePath = Self.bundlePath(of: app)
        }

        var title: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXTitleAttribute as CFString, &title) == .success,
           let titleStr = title as? String {
            win.title = titleStr
        }

        // Apply the snapshot path's (`describe`) eligibility gates so this AX-event fast-path can't
        // emit a window `describe()` would reject. Firefox fires kAXFocusedWindowChangedNotification
        // for an empty-title, non-standard Gecko utility window; without these gates it becomes a
        // phantom *focused* taskbar button that steals the pressed state from the real window it
        // shadows (the multi-window pressed-state bug). A brand-new real window still passes here
        // and the fast-path shows it instantly; the 500ms snapshot reconciles everything else.
        if let subrole = nonStandardSubrole(of: element) {
            dbg("event-drop cg=\(cgID) '\(win.appName)' reason=subrole=\(subrole)")
            return nil
        }
        if win.title.isEmpty {
            dbg("event-drop cg=\(cgID) '\(win.appName)' reason=no-title")
            return nil
        }
        // Mirror describe()'s shell-chrome gate too (review: maintainability, validated — this
        // path lacked it, the third recurrence of the two-paths-drift bug class): without it a
        // shell chrome window can flash as a phantom button until the snapshot prunes it.
        if isShellChrome(pid: pid, title: win.title) {
            dbg("event-drop cg=\(cgID) '\(win.appName)' reason=shell-chrome")
            return nil
        }

        var position: CFTypeRef?
        var size: CFTypeRef?
        var rect = Bevel_Helper_V1_PixelRect()
        if AXUIElementCopyAttributeValue(element, kAXPositionAttribute as CFString, &position) == .success,
           AXUIElementCopyAttributeValue(element, kAXSizeAttribute as CFString, &size) == .success {
            // Guard on the CFTypeID before casting — a misbehaving AX server could hand
            // back a non-AXValue CFType, which a force cast would crash on.
            if let posVal = position, CFGetTypeID(posVal) == AXValueGetTypeID() {
                var pt = CGPoint.zero
                AXValueGetValue(posVal as! AXValue, .cgPoint, &pt)
                rect.x = clampToInt32(pt.x)
                rect.y = clampToInt32(pt.y)
            }
            if let sizeVal = size, CFGetTypeID(sizeVal) == AXValueGetTypeID() {
                var sz = CGSize.zero
                AXValueGetValue(sizeVal as! AXValue, .cgSize, &sz)
                rect.width = clampToInt32(sz.width)
                rect.height = clampToInt32(sz.height)
            }
        }
        win.frame = rect

        // Mirror describe()'s transient gate (same review finding), now that the frame is known:
        // the shell's own tooltip/menu popups must never become taskbar buttons via the fast path.
        if isBevelTransient(pid: pid, cgID: cgID, axMap: [cgID: element], isMinimized: false,
                            frameWidth: Int(rect.width), frameHeight: Int(rect.height)) {
            dbg("event-drop cg=\(cgID) '\(win.appName)' reason=bevel-transient")
            return nil
        }

        // Only a window that passed every gate lends its title to later passes — a panel's title
        // must not let it in once its app stops answering and its subrole can no longer be read.
        rememberAXTitle(win.title, cgID: cgID, pid: pid)
        return win
    }

    /// Dedicated CFRunLoop thread that pumps the AXObservers and the app-launch hook (see
    /// `axRunLoop`). Blocks until the run loop reference is published, so `init` can start the
    /// poll — which registers observers — knowing the run loop exists.
    private func startAXRunLoopThread() {
        let thread = Thread { [weak self] in
            guard let self else { return }
            self.axRunLoop = CFRunLoopGetCurrent()

            // App-launch hook: register a launching app's observer BEFORE it draws its first
            // window, so kAXWindowCreatedNotification fires instantly instead of waiting for the
            // next poll tick. Delivered on this thread's run loop.
            self.launchObserverToken = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didLaunchApplicationNotification,
                object: nil, queue: nil
            ) { [weak self] note in
                guard let self,
                      let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
                else { return }
                self.addObserver(for: app.processIdentifier)
            }

            // App-activation hook: the frontmost app changed. AX's per-app window notifications do
            // NOT fire on an app-to-app switch (the new app's internal focused window is unchanged),
            // so without this the taskbar could only catch external switches on the 2s snapshot poll
            // — clicking a taskbar button updated instantly, but Cmd-Tab / Dock / clicking a window
            // felt dead. Broadcast the newly-frontmost app's focused window immediately.
            self.activateObserverToken = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didActivateApplicationNotification,
                object: nil, queue: nil
            ) { [weak self] note in
                guard let self,
                      let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
                else { return }
                self.broadcastFocusForApp(pid: app.processIdentifier)
            }

            // Active-Space-change hook: the user switched Spaces (desktops). Schedule a SINGLE
            // debounced reconcile after a settle delay so it runs AFTER the Space-switch animation,
            // not during — a mid-animation enumeration reads the transient on-screen set and takes
            // several poll rounds to converge. Cancel any pending work so a burst of rapid switches
            // collapses to one trailing refresh. The notification is delivered on the MAIN thread;
            // `reconcile()` does CGWindowList + AX round-trips, so we hop to a global queue via
            // `asyncAfter` — that both delays past the animation and keeps the heavy work off the
            // main thread (reconcile is thread-agnostic: all shared state goes through stateLock).
            self.spaceObserverToken = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.activeSpaceDidChangeNotification,
                object: nil, queue: nil
            ) { [weak self] _ in
                guard let self else { return }
                self.observerLock.lock()
                self.spaceReconcileWork?.cancel()
                let work = DispatchWorkItem { [weak self] in self?.reconcile() }
                self.spaceReconcileWork = work
                self.observerLock.unlock()
                DispatchQueue.global(qos: .userInitiated).asyncAfter(deadline: .now() + 0.30, execute: work)
            }

            self.axRunLoopReady.signal()

            // A no-op port keeps the run loop from returning immediately when it has no sources.
            RunLoop.current.add(NSMachPort(), forMode: .common)
            CFRunLoopRun()
        }
        thread.name = "bevel.ax.runloop"
        thread.start()
        axRunLoopReady.wait()
    }

    /// Register per-app AXObservers for all currently visible window owners, and drop observers
    /// for owners that are gone. Called from the reconciliation poll.
    private func ensureObservers(for pids: Set<pid_t>) {
        let ownPID = getpid()
        let currentPIDs: Set<pid_t> = stateLock.withLock { Set(axObservers.keys) }

        for pid in pids.subtracting(currentPIDs).subtracting([ownPID]) {
            addObserver(for: pid)
        }

        // Remove observers for PIDs that are no longer visible.
        guard let runLoop = axRunLoop else { return }
        for pid in currentPIDs.subtracting(pids) {
            if let observer = stateLock.withLock({ axObservers.removeValue(forKey: pid) }) {
                CFRunLoopRemoveSource(runLoop, AXObserverGetRunLoopSource(observer), .defaultMode)
            }
        }
    }

    /// Register an AXObserver for a single app (idempotent), adding its run-loop source to the AX
    /// run loop so its notifications actually fire. Safe to call from the poll thread AND the
    /// launch hook — `observerLock` serializes the check-create-insert.
    private func addObserver(for pid: pid_t) {
        guard pid != getpid(), let runLoop = axRunLoop else { return }
        // Never (re)register an observer after shutdown — the launch hook or an
        // in-flight poll could otherwise resurrect observers we just tore down.
        if (stateLock.withLock { isShutdown }) { return }

        observerLock.lock()
        defer { observerLock.unlock() }
        if (stateLock.withLock { axObservers[pid] }) != nil { return }

        var observer: AXObserver?
        let refcon = Unmanaged.passUnretained(self).toOpaque()
        guard AXObserverCreate(pid, axObserverCallback, &observer) == .success, let observer else { return }

        let appElement = AXUIElementCreateApplication(pid)
        _ = _AXUIElementSetMessagingTimeout(appElement, 1.0)
        for notif in [
            kAXFocusedWindowChangedNotification,
            kAXWindowCreatedNotification,
            kAXUIElementDestroyedNotification,
        ] {
            let result = AXObserverAddNotification(observer, appElement, notif as CFString, refcon)
            // Not granted yet, or the app is still starting. Without a stored observer the next poll tries again.
            if result == .apiDisabled || result == .cannotComplete { return }
        }

        // Register per-window notifications on existing windows.
        var windows: CFTypeRef?
        if AXUIElementCopyAttributeValue(appElement, kAXWindowsAttribute as CFString, &windows) == .success,
           let windowList = windows as? [AXUIElement] {
            for axWin in windowList {
                observeWindow(axWin, observer: observer, refcon: refcon)
            }
        }

        CFRunLoopAddSource(runLoop, AXObserverGetRunLoopSource(observer), .defaultMode)
        CFRunLoopWakeUp(runLoop)
        stateLock.withLock { axObservers[pid] = observer }
    }

    private func removeAllObservers() {
        let all: [pid_t: AXObserver] = stateLock.withLock {
            let copy = axObservers
            axObservers.removeAll()
            return copy
        }
        guard let runLoop = axRunLoop, !all.isEmpty else { return }
        // Snapshot the sources into a plain array so the teardown closure captures
        // only locals (never self — that would resurrect a deallocating instance).
        let sources = all.values.map { AXObserverGetRunLoopSource($0) }
        // Remove the run-loop sources ON the AX run-loop thread. AXObserver callbacks
        // fire on that same thread, so performing removal there guarantees no callback
        // is executing when the source disappears. Combined with dropping our strong
        // refs to the observers above (ARC then invalidates them), this closes the race
        // where a callback could fire with a now-dangling `passUnretained` refcon while
        // the instance is being torn down in shutdown()/deinit.
        performOnAXRunLoopSync {
            for source in sources {
                CFRunLoopRemoveSource(runLoop, source, .defaultMode)
            }
        }
    }

    /// Run `work` synchronously on the AX run-loop thread. AXObserver callbacks execute
    /// on that thread, so work scheduled here can never overlap an in-flight callback.
    /// When already on that thread (teardown triggered from within a callback), run inline
    /// to avoid waiting on ourselves. Callers must ensure the run loop is still running
    /// (i.e. before CFRunLoopStop) or the block would never execute.
    private func performOnAXRunLoopSync(_ work: @escaping () -> Void) {
        guard let runLoop = axRunLoop else { work(); return }
        if CFEqual(CFRunLoopGetCurrent(), runLoop) {
            work()
            return
        }
        let done = DispatchSemaphore(value: 0)
        CFRunLoopPerformBlock(runLoop, CFRunLoopMode.commonModes.rawValue) {
            work()
            done.signal()
        }
        CFRunLoopWakeUp(runLoop)
        done.wait()
    }

    // MARK: - Reconciliation poll (LOAD-BEARING)

    /// Start the mandatory reconciliation poll. AX notifications are unreliable
    /// (especially for windows that are closed without going through AX), so this
    /// poll is the authoritative backstop. Runs at ≥1s interval.
    private func startReconciliationPoll() {
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { break }
                self.reconcile()
                // 500ms backstop. The AX run loop now delivers window-created notifications
                // near-instantly for observed apps, so this only covers the gap before an app's
                // observer is registered and AX events macOS drops (halved from 1s — bevel latency).
                try? await Task.sleep(nanoseconds: 500_000_000) // 500ms
            }
        }
    }

    /// Full reconciliation: enumerate windows, diff against the store, emit deltas.
    /// Windowless-running regular apps (bevel-ww71): every `.regular` (Dock) app that is running but does
    /// NOT own a kept window. Same activation-policy gate as `describe()` (so `.accessory` menu-bar agents,
    /// already surfaced via the systray mirror, aren't double-represented), minus Bevel's own processes.
    /// Keyed by bundle id — stable across the app's window lifecycle. `windowPIDs` is the set of PIDs that
    /// own a real kept window this poll.
    private func computeAppPresence(windowPIDs: Set<pid_t>, runningApps: [pid_t: NSRunningApplication]) -> [String: Bevel_Helper_V1_TaskbarWindow] {
        let ownPID = getpid()
        var result: [String: Bevel_Helper_V1_TaskbarWindow] = [:]
        for app in runningApps.values {
            guard app.activationPolicy == .regular else { continue }
            let pid = app.processIdentifier
            if pid == ownPID || pid == parentPID { continue }
            if windowPIDs.contains(pid) { continue }              // owns a window → shown as a window button
            guard let bundle = app.bundleIdentifier, !bundle.isEmpty else { continue }
            var win = Bevel_Helper_V1_TaskbarWindow()
            win.windowID = "app:" + bundle
            win.appBundleID = bundle
            win.appBundlePath = Self.bundlePath(of: app)
            win.appName = app.localizedName ?? bundle
            win.pid = pid
            win.isAppPresence = true
            win.appIconPng = cachedAppIconPNG(bundleID: bundle)
            result[bundle] = win
        }
        return result
    }

    /// Always-on, at most one line per pass and only when something needed a fallback: the witness for
    /// the one-pass LaunchServices glitch. Called by reconcile AND ListWindows/Changes-snapshot passes;
    /// only reconcile prunes the owner cache and re-arms the dedupe. `[BEVEL-WIN]` lines reach
    /// bevel-restart.log even without BEVEL_DEBUG_WINDOWS (HelperProcessHost).
    private func reportResolution(_ pass: SnapshotPass, forReconcile: Bool) {
        let picture = OwnerLookupReport.picture(pass.resolution)
        // Only the reconcile pass prunes the owner cache, so only it needs the listed-PID set.
        let listedPIDs: Set<pid_t> = forReconcile
            ? Set(pass.entries.compactMap { $0[kCGWindowOwnerPID as String] as? pid_t }) : []

        // Passes can overlap (poll task, post-Space-switch queue, gRPC calls): decide under the lock,
        // write outside it.
        let shouldWrite: Bool = stateLock.withLock {
            if forReconcile { resolvedAppCache = resolvedAppCache.filter { listedPIDs.contains($0.key) } }
            let d = OwnerLookupReport.decide(key: picture.key, last: lastResolutionKey, forReconcile: forReconcile)
            lastResolutionKey = d.last
            return d.write
        }
        guard shouldWrite else { return }
        FileHandle.standardError.write(Data(OwnerLookupReport.line(picture, runningApplications: pass.runningApps.count).utf8))
    }

    /// Last owner-lookup glitch picture written; consecutive repeats are suppressed. Guarded by `stateLock`.
    private var lastResolutionKey = ""

    private func reconcile() {
        // Begin a generation BEFORE reading CG: only fast-path announcements made before this point
        // may be taken back by this pass (FastPathLedger).
        let generation: UInt64 = stateLock.withLock { passGeneration += 1; return passGeneration }
        // One pass = one consistent picture. `.optionAll` inside `beginPass` keeps minimized windows in
        // the set (else they'd be diffed as CLOSED every poll, bevel-m2.3); the SAME builder ListWindows
        // uses means the poll path carries icons + minimized state (bevel-m2.1 / bevel-m2.3).
        let pass = beginPass(forReconcile: true)
        let kept = listWindows(pass)
        reportResolution(pass, forReconcile: true)
        var newStore: [CGWindowID: Bevel_Helper_V1_TaskbarWindow] = [:]
        for win in kept {
            if let id = CGWindowID(win.windowID) { newStore[id] = win }
        }

        // Diff against the store using only the windows we actually keep — describe()
        // drops phantom zero-frame windows, so opened/closed reflect the taskbar's view.
        let currentSet = Set(newStore.keys)
        let previousSet: Set<CGWindowID> = stateLock.withLock { Set(windowStore.keys) }
        // bevel-qb19 review: captured BEFORE the store swap below — an app whose last window just
        // closed owns a window last pass, which is what tells "last-window-close" apart from a
        // genuine windowless launch in the presence stamp.
        let prevWindowPIDs: Set<pid_t> = stateLock.withLock { Set(windowStore.values.map { $0.pid }) }
        let opened = currentSet.subtracting(previousSet)
        let closed = previousSet.subtracting(currentSet)
        // Fast-path-only windows this pass did not confirm: never in the store, so `closed` cannot
        // cover them, and without this they stayed on the taskbar for good (bevel-bg5o).
        let takenBack = stateLock.withLock {
            fastPathLedger.settle(kept: currentSet, passGeneration: generation)
        }.filter { !previousSet.contains($0) }

        // Emit OPENED events.
        for cgID in opened {
            guard let win = newStore[cgID] else { continue }
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .opened
            change.window = win
            broadcast(change)
        }

        // Take back unconfirmed fast-path announcements (id-only stub, like a closed window the store
        // no longer describes).
        for cgID in takenBack {
            dbg("fast-path take-back cg=\(cgID): announced by an AX event, not kept by the snapshot")
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .closed
            var stub = Bevel_Helper_V1_TaskbarWindow()
            stub.windowID = String(cgID)
            change.window = stub
            broadcast(change)
        }

        // Emit CLOSED events.
        for cgID in closed {
            let win = stateLock.withLock { windowStore[cgID] }
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .closed
            if let win {
                change.window = win
            } else {
                var stub = Bevel_Helper_V1_TaskbarWindow()
                stub.windowID = String(cgID)
                change.window = stub
            }
            broadcast(change)
        }

        // Emit MOVED and TITLE_CHANGED for windows whose frame or title changed.
        for (cgID, newWin) in newStore {
            guard let oldWin = stateLock.withLock({ windowStore[cgID] }) else { continue }

            let frameChanged = oldWin.frame.x != newWin.frame.x
                || oldWin.frame.y != newWin.frame.y
                || oldWin.frame.width != newWin.frame.width
                || oldWin.frame.height != newWin.frame.height

            let titleChanged = oldWin.title != newWin.title
            let focusChanged = oldWin.isFocused != newWin.isFocused
            let minimizedChanged = oldWin.isMinimized != newWin.isMinimized

            if frameChanged {
                var change = Bevel_Helper_V1_WindowChange()
                change.kind = .moved
                change.window = newWin
                broadcast(change)
            }

            if titleChanged {
                var change = Bevel_Helper_V1_WindowChange()
                change.kind = .titleChanged
                change.window = newWin
                broadcast(change)
            }

            if focusChanged {
                var change = Bevel_Helper_V1_WindowChange()
                change.kind = .focused
                change.window = newWin
                broadcast(change)
            }

            // Minimize/restore backstop: the AXObserver may miss the miniaturize
            // notification, so the poll re-derives it from AX and emits the delta
            // itself (bevel-m2.3). The window stays listed either way.
            if minimizedChanged {
                var change = Bevel_Helper_V1_WindowChange()
                change.kind = newWin.isMinimized ? .minimized : .deminimized
                change.window = newWin
                broadcast(change)
            }
        }

        // Update the store atomically. `storePrimed` flips here so the NEXT pass can tell a genuine
        // "newly appeared" from the initial fill (bevel-qb19).
        stateLock.withLock {
            windowStore = newStore
            storePrimed = true
        }

        // App-presence (bevel-ww71): windowless-running apps = running .regular apps minus those owning a
        // kept window this poll. Diffed + emitted as OPENED/CLOSED synthetic windows, exactly like windows,
        // so the merge transition is just: app opens a window → its PID enters windowPIDs → the presence
        // entry drops (CLOSED) while the real window arrives (OPENED); the C# projector suppresses the
        // presence entry for that bundle in the overlap frame so there's never a visible duplicate.
        let windowPIDs = Set(newStore.values.map { $0.pid })
        var newApps = computeAppPresence(windowPIDs: windowPIDs, runningApps: pass.runningApps)
        let prevApps: [String: Bevel_Helper_V1_TaskbarWindow] = stateLock.withLock { appStore }
        let prevAppKeys = Set(prevApps.keys)
        let curAppKeys = Set(newApps.keys)

        // App-presence entries carry the attention signal too (bevel-qb19): a windowless app
        // APPEARING while not foreground is the launch-bounce moment. Sticky for entries that
        // persist across passes, stamped only on genuine appearance (not the initial fill, and
        // NOT when the app merely lost its last window — that would pulse the icon-only button).
        for (bundle, var app) in newApps {
            let prev = prevApps[bundle]
            app.attentionAt = Self.appPresenceStamp(
                primed: pass.primed,
                previouslyPresent: prev != nil,
                previousAttentionAt: prev?.attentionAt ?? 0,
                appPID: app.pid,
                foregroundPID: pass.foregroundPID,
                ownedWindowLastPass: prevWindowPIDs.contains(app.pid),
                nowMs: pass.nowMs)
            newApps[bundle] = app
        }

        for bundle in curAppKeys.subtracting(prevAppKeys) {
            guard let app = newApps[bundle] else { continue }
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .opened
            change.window = app
            broadcast(change)
        }
        for bundle in prevAppKeys.subtracting(curAppKeys) {
            let app = stateLock.withLock { appStore[bundle] }
            var change = Bevel_Helper_V1_WindowChange()
            change.kind = .closed
            if let app {
                change.window = app
            } else {
                var stub = Bevel_Helper_V1_TaskbarWindow()
                stub.windowID = "app:" + bundle
                change.window = stub
            }
            broadcast(change)
        }
        stateLock.withLock {
            appStore = newApps
            appStorePrimed = true
        }
    }
}