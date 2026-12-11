import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

// MARK: - Whiteboard (optional, non-BLE panel)

enum WhiteboardTool { case pencil, eraser }

private struct WhiteboardStroke {
    var points: [CGPoint]
    let tool: WhiteboardTool
    let lineWidth: CGFloat
}

/// Freeform drawing surface, a movable panel in the shared canvas. The strokes are scratch
/// space that clears when the panel is closed, and the box position is ephemeral `@State` —
/// nothing here is worth persisting, unlike the telemetry or Race Day panels.
struct WhiteboardPanel: View {
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    private static let size = CGSize(width: 420, height: 300)
    private static let canvasHeight: CGFloat = 220
    private static let pencilWidth: CGFloat = 3
    private static let eraserWidth: CGFloat = 26

    @State private var geometry = PanelState(x: 0.5, y: 0.55)
    @State private var strokes: [WhiteboardStroke] = []
    @State private var currentStroke: WhiteboardStroke?
    @State private var tool: WhiteboardTool = .pencil

    var body: some View {
        MovablePanel(
            geometry: $geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: "Whiteboard", glyph: "✎", tint: Theme.violet,
                baseSize: Self.size,
                closable: true
            ),
            onClose: onClose
        ) {
            canvasArea
            toolbar
        }
    }

    /// A dedicated backing layer: eraser strokes use `.clear` blend mode, which wipes
    /// pixels out of this canvas's own buffer and reveals whatever sits behind it —
    /// here the void-colored background drawn separately, not inside the same draw pass.
    private var canvasArea: some View {
        Canvas { context, _ in
            for stroke in strokes { Self.draw(stroke, in: &context) }
            if let currentStroke { Self.draw(currentStroke, in: &context) }
        }
        .frame(width: Self.size.width, height: Self.canvasHeight)
        .background(Theme.void)
        .contentShape(Rectangle())
        .gesture(drawGesture)
        .overlay(Rectangle().strokeBorder(Theme.ink.opacity(0.3), lineWidth: 1))
    }

    private static func draw(_ stroke: WhiteboardStroke, in context: inout GraphicsContext) {
        guard let first = stroke.points.first else { return }
        var path = Path()
        if stroke.points.count > 1 {
            path.addLines(stroke.points)
        } else {
            // A tap with no drag: still leave a dot rather than nothing.
            path.addEllipse(in: CGRect(x: first.x - stroke.lineWidth / 2, y: first.y - stroke.lineWidth / 2, width: stroke.lineWidth, height: stroke.lineWidth))
        }
        let style = StrokeStyle(lineWidth: stroke.lineWidth, lineCap: .round, lineJoin: .round)
        if stroke.tool == .eraser {
            context.blendMode = .clear
            context.stroke(path, with: .color(.white), style: style)
            context.blendMode = .normal
        } else {
            context.stroke(path, with: .color(Theme.cyan), style: style)
        }
    }

    private var toolbar: some View {
        HStack(spacing: 8) {
            toolButton(.pencil, glyph: "✎", label: "Pencil")
            toolButton(.eraser, glyph: "▭", label: "Eraser")
            Spacer(minLength: 0)
            ChromeButton(title: "Clear", glyph: "↺") {
                strokes = []
                currentStroke = nil
            }
        }
        .padding(8)
        .background(Theme.panelDark)
    }

    private func toolButton(_ candidate: WhiteboardTool, glyph: String, label: String) -> some View {
        ChromeButton(title: label, glyph: glyph, tint: tool == candidate ? Theme.violet : nil) {
            tool = candidate
        }
    }

    private var drawGesture: some Gesture {
        DragGesture(minimumDistance: 0, coordinateSpace: .local)
            .onChanged { value in
                let width = tool == .pencil ? Self.pencilWidth : Self.eraserWidth
                if currentStroke == nil {
                    currentStroke = WhiteboardStroke(points: [value.location], tool: tool, lineWidth: width)
                } else {
                    currentStroke?.points.append(value.location)
                }
            }
            .onEnded { _ in
                if let currentStroke { strokes.append(currentStroke) }
                currentStroke = nil
            }
    }
}

// MARK: - Race countdown (optional, non-BLE panel)

/// Days-to-target readout, a movable panel in the shared canvas. The race name/date and
/// the box geometry both live in `RaceCountdownStore`, so they survive relaunches; the
/// container (`MovablePanel`) supplies move, resize, and close.
struct RaceCountdownPanel: View {
    @ObservedObject var store: RaceCountdownStore
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    private static let width: CGFloat = 260

    @State private var isEditing = false
    @State private var draftName = ""
    @State private var draftDate = Date()

    private var daysRemaining: Int? {
        guard let date = store.date else { return nil }
        let calendar = Calendar.current
        let start = calendar.startOfDay(for: Date())
        let target = calendar.startOfDay(for: date)
        return calendar.dateComponents([.day], from: start, to: target).day
    }

    var body: some View {
        MovablePanel(
            geometry: $store.geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: "Race Day", glyph: "⚑", tint: Theme.amber,
                baseSize: CGSize(width: Self.width, height: 150),
                closable: true
            ),
            onClose: onClose
        ) {
            content
        }
    }

    @ViewBuilder
    private var content: some View {
        if isEditing || store.date == nil {
            editor
        } else {
            readout
        }
    }

    private var readout: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(store.name.isEmpty ? "RACE" : store.name.uppercased())
                .font(Theme.pixel(10, .heavy)).kerning(1.4)
                .foregroundStyle(Theme.inkFaint)
                .lineLimit(1)
            if let daysRemaining { countdownDigits(daysRemaining) }
            ChromeButton(title: "Edit", glyph: "✎") {
                draftName = store.name
                draftDate = store.date ?? Date()
                isEditing = true
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func countdownDigits(_ days: Int) -> some View {
        let label: String
        switch days {
        case ..<0: label = "T+\(-days)"
        case 0: label = "TODAY"
        default: label = "T-\(days)"
        }
        let color = days <= 0 ? Theme.lime : Theme.amber
        return Text(label)
            .font(Theme.pixel(26, .black)).kerning(1)
            .foregroundStyle(color)
            .phosphor(color, radius: 8)
    }

    private var editor: some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField("Race name", text: $draftName)
                .textFieldStyle(.plain)
                .font(Theme.pixel(10, .heavy))
                .foregroundStyle(Theme.ink)
                .padding(6)
                .background(Theme.panelDark)
            DatePicker("", selection: $draftDate, displayedComponents: .date)
                .datePickerStyle(.field)
                .labelsHidden()
            HStack(spacing: 8) {
                ChromeButton(title: "Save", glyph: "✓", tint: Theme.lime) {
                    store.set(name: draftName, date: draftDate)
                    isEditing = false
                }
                if store.date != nil {
                    ChromeButton(title: "Clear", glyph: "↺") {
                        store.clear()
                        isEditing = false
                    }
                }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

// MARK: - Web page (optional, non-BLE panel)

/// Owns the actual `WKWebView` and mirrors its navigation state into `@Published`
/// properties so SwiftUI controls (back/forward/reload, loading spinner) can react
/// to it. The web view itself is long-lived — created once per panel instance, not
/// recreated on every SwiftUI body evaluation the way a value type would force.
@MainActor
private final class WebPageController: NSObject, ObservableObject, WKNavigationDelegate {
    let webView: WKWebView
    @Published var canGoBack = false
    @Published var canGoForward = false
    @Published var isLoading = false
    @Published var pageTitle = ""

    /// `webView.title` isn't reliably populated by the time `didFinish` runs — WebKit
    /// updates it via KVO on its own schedule, sometimes a beat later — so it's observed
    /// directly instead of read synchronously off the delegate callback.
    private var titleObservation: NSKeyValueObservation?

    override init() {
        webView = WKWebView()
        super.init()
        webView.navigationDelegate = self
        titleObservation = webView.observe(\.title, options: [.new]) { [weak self] _, change in
            let title = change.newValue.flatMap { $0 } ?? ""
            Task { @MainActor in self?.pageTitle = title }
        }
    }

    /// Bare host names load as `https://`; anything with an explicit scheme is left
    /// alone so `http://` still works for sites without TLS.
    func load(_ text: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let withScheme = trimmed.contains("://") ? trimmed : "https://\(trimmed)"
        guard let url = URL(string: withScheme) else { return }
        webView.load(URLRequest(url: url))
    }

    func goBack() { webView.goBack() }
    func goForward() { webView.goForward() }
    func reload() { webView.reload() }

    func webView(_ webView: WKWebView, didStartProvisionalNavigation navigation: WKNavigation!) {
        isLoading = true
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        isLoading = false
        canGoBack = webView.canGoBack
        canGoForward = webView.canGoForward
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        isLoading = false
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        isLoading = false
    }
}

/// Hosts a pre-built `WKWebView`. Deliberately doesn't create the view itself —
/// `WebPageController` owns it — so SwiftUI re-evaluating this wrapper never tears
/// down and rebuilds the page.
private struct WebPageHost: NSViewRepresentable {
    let webView: WKWebView
    func makeNSView(context: Context) -> WKWebView { webView }
    func updateNSView(_ nsView: WKWebView, context: Context) {}
}

/// Floating browser panel, same drag/close skeleton as `WhiteboardPanel` and
/// `RaceCountdownPanel`. The last URL loaded is persisted via `WebPageStore` so
/// reopening the panel — even after a rebuild — returns to the same page instead
/// of a blank view.
struct WebPagePanel: View {
    @ObservedObject var store: WebPageStore
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    @StateObject private var controller = WebPageController()
    @State private var addressText = ""

    private static let size = CGSize(width: 480, height: 340)

    var body: some View {
        MovablePanel(
            geometry: $store.geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: controller.pageTitle.isEmpty ? "Web Page" : controller.pageTitle + (controller.isLoading ? " …" : ""),
                glyph: "⊞", tint: Theme.lime,
                baseSize: Self.size,
                closable: true
            ),
            onClose: onClose
        ) {
            addressBar
            WebPageHost(webView: controller.webView)
                .frame(width: Self.size.width, height: Self.size.height)
        }
        .onAppear {
            addressText = store.urlString
            if !store.urlString.isEmpty { controller.load(store.urlString) }
        }
    }

    private var addressBar: some View {
        HStack(spacing: 6) {
            ChromeButton(title: "Back", glyph: "◀") { controller.goBack() }
                .disabled(!controller.canGoBack)
            ChromeButton(title: "Fwd", glyph: "▶") { controller.goForward() }
                .disabled(!controller.canGoForward)
            ChromeButton(title: "Reload", glyph: "↺") { controller.reload() }
            TextField("URL or search", text: $addressText)
                .textFieldStyle(.plain)
                .font(Theme.pixel(9, .heavy))
                .foregroundStyle(Theme.ink)
                .padding(6)
                .background(Theme.panelDark)
                .onSubmit(go)
            ChromeButton(title: "Go", glyph: "→", action: go)
        }
        .padding(8)
        .background(Theme.panelDark)
    }

    private func go() {
        store.urlString = addressText
        controller.load(addressText)
    }
}

// MARK: - Stopwatch (optional, non-BLE panel)

/// A plain start/stop stopwatch, a movable panel in the shared canvas. It has nothing to
/// do with a sensor or the workout clock — no engine time, no plan — so its state is
/// ephemeral `@State`, cleared when the panel is closed, exactly like `WhiteboardPanel`.
///
/// Time is kept as an accumulator plus the anchor of the current running segment, so a
/// pause is just "fold the running segment into the accumulator and drop the anchor."
/// A `TimelineView` redraws the readout; the elapsed value is always derived from wall
/// clock, never a tick counter, so a stalled frame never drifts the count.
struct StopwatchPanel: View {
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    private static let size = CGSize(width: 240, height: 150)

    @State private var geometry = PanelState(x: 0.5, y: 0.5)
    /// Time banked from earlier running segments, before the current one.
    @State private var accumulated: TimeInterval = 0
    /// Start of the segment currently running, or `nil` while stopped.
    @State private var runStart: Date? = nil

    private var running: Bool { runStart != nil }

    var body: some View {
        MovablePanel(
            geometry: $geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: "Stopwatch", glyph: "◷", tint: Theme.cyan,
                baseSize: Self.size,
                closable: true
            ),
            onClose: onClose
        ) {
            content
        }
    }

    private var content: some View {
        VStack(alignment: .leading, spacing: 12) {
            TimelineView(.periodic(from: .now, by: 1.0 / 30.0)) { context in
                Text(Self.format(elapsed(at: context.date)))
                    .font(Theme.pixel(30, .black)).kerning(1)
                    .foregroundStyle(Theme.cyan)
                    .phosphor(Theme.cyan, radius: 8)
                    .lineLimit(1)
            }
            HStack(spacing: 8) {
                ChromeButton(
                    title: running ? "Stop" : "Start",
                    glyph: running ? "■" : "▶",
                    tint: running ? Theme.amber : Theme.lime
                ) {
                    toggle()
                }
                ChromeButton(title: "Reset", glyph: "↺") { reset() }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func elapsed(at date: Date) -> TimeInterval {
        accumulated + (runStart.map { date.timeIntervalSince($0) } ?? 0)
    }

    private func toggle() {
        if let start = runStart {
            accumulated += Date().timeIntervalSince(start)
            runStart = nil
        } else {
            runStart = Date()
        }
    }

    private func reset() {
        runStart = nil
        accumulated = 0
    }

    /// `mm:ss.cc`, growing an hours field only once the hour is passed.
    static func format(_ t: TimeInterval) -> String {
        let clamped = max(t, 0)
        let whole = Int(clamped)
        let hours = whole / 3600, minutes = (whole % 3600) / 60, seconds = whole % 60
        let centis = Int((clamped - Double(whole)) * 100)
        return hours > 0
            ? String(format: "%d:%02d:%02d.%02d", hours, minutes, seconds, centis)
            : String(format: "%02d:%02d.%02d", minutes, seconds, centis)
    }
}
