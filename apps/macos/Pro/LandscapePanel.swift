import SwiftUI
import WebKit

// MARK: - Landscape (optional panel)

/// Drives the bundled shan-shui-inf page (`vendor/shan-shui-inf`, copied into the app's
/// Resources/landscape at build time). The page itself is unmodified; `landscape-bridge.js`
/// is injected once it loads and exposes `trainpaneLandscape.update(...)`, which this calls.
@MainActor
final class LandscapeController: NSObject, ObservableObject, WKNavigationDelegate {
    let webView: WKWebView
    /// False until the page and the bridge are in place, so no update is sent into a
    /// page that cannot take it.
    private var ready = false
    /// So a bridge failure is logged once, not twice a second.
    private var reportedBridgeError = false
    /// Travel outside a workout, the panel's own. During a workout the scene follows the workout's count instead (`SensorSnapshot.workoutLandscapeMeters`).
    private let travel = LandscapeTravel()
    /// Where the panel's own travel starts counting from: the workout's distance once a
    /// workout ends, so the scene carries on from there instead of jumping back.
    private var travelOffset = 0.0
    /// The workout's distance at the last update, while following one.
    private var workoutMeters: Double?
    /// The scene on screen or loading, so a second request for the same one — the panel
    /// appears twice as the window comes up — does not generate the hills twice.
    private var currentSeed: String?
    /// Absolute: `resourceURL` is relative to the bundle, and a relative URL loses its
    /// base in `URLComponents`, which `loadFileURL` then rejects by throwing.
    private static let resources = Bundle.main.resourceURL?.appendingPathComponent("landscape").absoluteURL

    override init() {
        let configuration = WKWebViewConfiguration()
        if let url = Self.resources?.appendingPathComponent("landscape-bridge.js"),
           let bridge = try? String(contentsOf: url, encoding: .utf8) {
            configuration.userContentController.addUserScript(
                WKUserScript(source: bridge, injectionTime: .atDocumentEnd, forMainFrameOnly: true)
            )
        } else {
            SessionLog.shared.error("landscape", "landscape-bridge.js missing from the app bundle")
        }
        webView = WKWebView(frame: .zero, configuration: configuration)
        super.init()
        webView.navigationDelegate = self
        // A minute of frame times for usage data (kept only if the athlete opted in).
        frameTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.reportFrames() }
        }
    }

    private var frameTimer: Timer?

    private func reportFrames() {
        guard ready, Usage.shared.enabled else { return }
        webView.evaluateJavaScript("trainpaneLandscape.takeFrameStats()") { result, _ in
            let parts = (result as? String)?.split(separator: ",").compactMap { UInt32($0) } ?? []
            guard parts.count == 3 else { return }
            Usage.shared.landscapeMinute(frames: parts[0], over20: parts[1], over33: parts[2])
        }
    }

    /// A fresh scene: new hills from `seed`, and travel back to zero. Called when the
    /// panel opens and whenever a workout starts.
    func restart(seed: String) {
        guard seed != currentSeed else { return }
        currentSeed = seed
        ready = false
        travel.reset()
        travelOffset = 0
        workoutMeters = nil
        guard let dir = Self.resources,
              var components = URLComponents(url: dir.appendingPathComponent("index.html"), resolvingAgainstBaseURL: false)
        else {
            SessionLog.shared.error("landscape", "No landscape resources in the app bundle")
            return
        }
        // The page reads its seed from the query string, the same as on the web.
        components.queryItems = [URLQueryItem(name: "seed", value: seed)]
        guard let url = components.url else {
            SessionLog.shared.error("landscape", "Could not build the scene URL")
            return
        }
        webView.loadFileURL(url, allowingReadAccessTo: dir)
        SessionLog.shared.info("landscape", "New scene, seed \(seed)")
    }

    /// Whatever the sensors report moves the scene: a treadmill's speed, otherwise a
    /// trainer's power. The figure follows the same inputs (see `mode(for:)`).
    func update(_ s: SensorSnapshot, km: Bool) {
        let now = ProcessInfo.processInfo.systemUptime
        if s.workoutActive {
            workoutMeters = s.workoutLandscapeMeters
            send(meters: s.workoutLandscapeMeters, mode: Self.mode(for: s), km: km)
            return
        }
        if let finished = workoutMeters {
            // The workout just ended: carry on from where it left off.
            workoutMeters = nil
            travel.reset()
            travelOffset = finished
        }
        let reading = travel.update(input: TravelInput(
            now: now,
            distanceMeters: s.hasDistance ? s.distanceMeters : nil,
            speedMps: s.hasPace ? s.speedMps : nil,
            powerWatts: s.hasPower ? s.powerWatts : nil
        ))
        send(meters: travelOffset + reading.meters, mode: Self.mode(for: s), km: km)
    }

    /// The figure: the workout's sport, or outside a workout whatever is moving the scene.
    private static func mode(for s: SensorSnapshot) -> String {
        switch s.workoutMode {
        case .running: return "run"
        case .biking: return "ride"
        case .mockSwim, nil:
            return !s.workoutActive && s.hasDistance ? "run" : !s.workoutActive && s.hasPower ? "ride" : "none"
        }
    }

    private func send(meters: Double, mode: String, km: Bool) {
        guard ready else { return }
        let unitMeters = km ? 1_000.0 : 1_609.344
        let unitLabel = km ? "km" : "mi"
        let script = "trainpaneLandscape.update(\(meters), '\(mode)', \(unitMeters), '\(unitLabel)')"
        webView.evaluateJavaScript(script) { [weak self] _, error in
            guard let error, let self, !self.reportedBridgeError else { return }
            self.reportedBridgeError = true
            SessionLog.shared.error("landscape", "Bridge call failed: \(error.localizedDescription)")
        }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        ready = true
        reportedBridgeError = false
        SessionLog.shared.info("landscape", "Scene loaded")
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        SessionLog.shared.warn("landscape", "Scene failed to load: \(error.localizedDescription)")
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        SessionLog.shared.warn("landscape", "Scene failed to load: \(error.localizedDescription)")
    }
}

/// Hosts the controller's long-lived web view, so SwiftUI redrawing the panel never
/// reloads the scene.
private struct LandscapeHost: NSViewRepresentable {
    let webView: WKWebView
    func makeNSView(context: Context) -> WKWebView { webView }
    func updateNSView(_ nsView: WKWebView, context: Context) {}
}

/// Endless ink-wash hills that scroll by distance travelled, with a runner or rider
/// standing in front. Display only — see `core/src/landscape.rs` for how a ride, which
/// has no distance of its own, moves the scene.
struct LandscapePanel: View {
    @ObservedObject var store: LandscapeStore
    @ObservedObject var sensors: SensorStore
    let km: Bool
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    @StateObject private var controller = LandscapeController()

    private static let size = CGSize(width: 520, height: 200)
    private static let tick = Timer.publish(every: 0.5, on: .main, in: .common).autoconnect()

    var body: some View {
        MovablePanel(
            geometry: $store.geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: "Landscape", glyph: "⛰", tint: Theme.amber,
                baseSize: Self.size,
                closable: true
            ),
            onClose: onClose
        ) {
            LandscapeHost(webView: controller.webView)
                .frame(width: Self.size.width, height: Self.size.height)
                // The scene is to look at; clicks belong to the panel (move, close).
                .allowsHitTesting(false)
        }
        .onAppear { controller.restart(seed: seed()) }
        .onChange(of: sensors.snapshot.workoutStartedAt) { started in
            if started != nil { controller.restart(seed: seed()) }
        }
        .onReceive(Self.tick) { _ in controller.update(sensors.snapshot, km: km) }
    }

    /// The page seeds its generator from a string; the clock gives each scene new hills.
    /// During a workout the workout's start time is the seed, so reopening the panel
    /// mid-workout shows the same hills at the workout's distance.
    private func seed() -> String {
        String(Int((sensors.snapshot.workoutStartedAt ?? Date()).timeIntervalSince1970))
    }
}
