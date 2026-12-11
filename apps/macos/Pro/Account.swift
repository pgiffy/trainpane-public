import AppKit
import AuthenticationServices
import CryptoKit
import Foundation
import Security
import SwiftUI

// The TrainPane account: Authgear sign-in (email and password, or Google, on Authgear's
// hosted page), the Strava connection, and pushing workouts to the TrainPane API, which
// uploads them to Strava. See `docs/platform.md` and `backend/`.
//
// Sign-in is OAuth authorization code + PKCE in an ASWebAuthenticationSession: the app is
// a public client and holds no secret. The refresh token lives in the Keychain; access
// tokens only in memory.

// MARK: - Configuration

/// Where the Authgear project and the API are. The production values are built in; each one
/// can be overridden by an environment variable or by `~/.config/trainpane/account.json`
/// (`{"authgearEndpoint", "clientId", "apiUrl"}`, any subset), so a dev build can point at
/// a local backend.
struct AccountConfig {
    let authgearEndpoint: URL
    let clientID: String
    let apiBase: URL

    static let redirectScheme = "trainpane"
    static let redirectURI = "trainpane://oauth-callback"

    static let builtInAuthgearEndpoint = "https://trainpane.authgear.cloud"
    static let builtInClientID = "8aeae66fb1d40eb3"
    static let builtInAPIURL = "https://api.trainpane.com"

    private struct File: Decodable {
        let authgearEndpoint: String?
        let clientId: String?
        let apiUrl: String?
    }

    static func load() -> AccountConfig? {
        let env = ProcessInfo.processInfo.environment
        let path = AppPaths.config.appendingPathComponent("account.json")
        let file = (try? Data(contentsOf: path)).flatMap { try? JSONDecoder().decode(File.self, from: $0) }
        guard let endpoint = URL(string: env["TRAINPANE_AUTHGEAR_ENDPOINT"] ?? file?.authgearEndpoint ?? builtInAuthgearEndpoint),
              let api = URL(string: env["TRAINPANE_API_URL"] ?? file?.apiUrl ?? builtInAPIURL) else { return nil }
        let clientID = env["TRAINPANE_AUTHGEAR_CLIENT_ID"] ?? file?.clientId ?? builtInClientID
        return AccountConfig(authgearEndpoint: endpoint, clientID: clientID, apiBase: api)
    }
}

// MARK: - Keychain

/// The Authgear refresh token, the one long-lived credential the app keeps.
///
/// Read from the Keychain once per launch and kept in memory after that: macOS asks for
/// every read by an app the item doesn't already trust (one written by an earlier build
/// with a different signature, until the athlete picks Always Allow), so reading on every
/// API call meant a prompt for each.
private enum RefreshTokenStore {
    /// nil: not read yet this launch. .some(nil): read, and there's no token.
    private static var cached: String??
    private static let query: [String: Any] = [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "com.trainpane.Trainpane",
        kSecAttrAccount as String: "authgear-refresh-token",
    ]

    static func read() -> String? {
        if let cached { return cached }
        let token = readKeychain()
        cached = .some(token)
        return token
    }

    private static func readKeychain() -> String? {
        var item: CFTypeRef?
        var lookup = query
        lookup[kSecReturnData as String] = true
        lookup[kSecMatchLimit as String] = kSecMatchLimitOne
        guard SecItemCopyMatching(lookup as CFDictionary, &item) == errSecSuccess, let data = item as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func write(_ token: String) {
        // Authgear can hand back the same token on refresh: nothing to write, no prompt.
        if cached == .some(token) { return }
        cached = .some(token)
        SecItemDelete(query as CFDictionary)
        var add = query
        add[kSecValueData as String] = Data(token.utf8)
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let status = SecItemAdd(add as CFDictionary, nil)
        if status != errSecSuccess { SessionLog.shared.error("account", "Keychain write failed (\(status))") }
    }

    static func delete() {
        cached = .some(nil)
        SecItemDelete(query as CFDictionary)
    }
}

// MARK: - Web authentication

enum AccountError: LocalizedError {
    case cancelled
    case message(String)

    var errorDescription: String? {
        switch self {
        case .cancelled: return "Cancelled"
        case let .message(text): return text
        }
    }
}

/// One browser sheet at a time, for Authgear sign-in and for the Strava consent page.
/// Both end on a `trainpane://` redirect, which the session catches without the scheme
/// being registered system-wide.
@MainActor private final class WebAuth: NSObject, ASWebAuthenticationPresentationContextProviding {
    static let shared = WebAuth()
    private var session: ASWebAuthenticationSession?

    func start(_ url: URL) async throws -> URL {
        try await withCheckedThrowingContinuation { continuation in
            let session = ASWebAuthenticationSession(url: url, callbackURLScheme: AccountConfig.redirectScheme) { callback, error in
                if let callback {
                    continuation.resume(returning: callback)
                } else if let error = error as? ASWebAuthenticationSessionError, error.code == .canceledLogin {
                    continuation.resume(throwing: AccountError.cancelled)
                } else {
                    continuation.resume(throwing: error ?? AccountError.cancelled)
                }
            }
            session.presentationContextProvider = self
            // Shares cookies with the default browser, so a Google login there carries over.
            session.prefersEphemeralWebBrowserSession = false
            self.session = session
            if !session.start() {
                continuation.resume(throwing: AccountError.message("Could not open the sign-in window"))
            }
        }
    }

    nonisolated func presentationAnchor(for session: ASWebAuthenticationSession) -> ASPresentationAnchor {
        MainActor.assumeIsolated { NSApp.keyWindow ?? NSApp.windows.first ?? ASPresentationAnchor() }
    }
}

// MARK: - API shapes

struct APIUser: Decodable {
    struct Strava: Decodable {
        let connected: Bool
        let athleteName: String?
        /// Every athlete spot in the beta is taken (only when not connected).
        let full: Bool?
        /// Asked for a spot while it was full.
        let waitlisted: Bool?
    }
    /// Set up on trainpane.com/account; optional so an older API still decodes.
    struct Webhook: Decodable {
        let configured: Bool
    }
    /// The last FTP test's result; optional so an older API still decodes.
    struct Ftp: Decodable {
        let watts: Int
        let test: String
    }
    /// The free trial or subscription, worked out by the API (`backend/src/billing.js`);
    /// optional so an older API still decodes.
    struct Billing: Decodable {
        /// `trialing`, `active`, `past_due` or `expired`.
        let status: String
    }
    let id: String
    let strava: Strava
    let webhook: Webhook?
    let ftp: Ftp?
    let billing: Billing?
}

struct APIJob: Decodable {
    let id: String
    let workoutId: String
    let status: String
    let error: String
    let stravaActivityUrl: String?

    var isUploading: Bool { status == "approved" || status == "processing" }
}

private struct UserEnvelope: Decodable { let user: APIUser }
private struct JobEnvelope: Decodable { let job: APIJob }
private struct ConnectEnvelope: Decodable { let url: String }
private struct TerritoryEnvelope: Decodable { let board: String? }
private struct ErrorEnvelope: Decodable { let message: String }
private struct TokenResponse: Decodable {
    let access_token: String
    let refresh_token: String?
    let id_token: String?
    let expires_in: Double
}

// MARK: - Store

@MainActor final class AccountStore: ObservableObject {
    enum State { case notConfigured, signedOut, signedIn }

    @Published private(set) var state: State
    @Published private(set) var email = UserDefaults.standard.string(forKey: "accountEmail") ?? ""
    @Published private(set) var user: APIUser?
    @Published private(set) var busy = false
    /// The latest outcome, shown in the Account and Push popovers.
    @Published var status = "" {
        didSet { if !status.isEmpty, status != oldValue { SessionLog.shared.info("account", status) } }
    }
    /// The pushed workout being tracked, until the athlete closes the Push popover.
    @Published private(set) var job: APIJob?

    /// The account's last answer about its trial or subscription, kept across launches so
    /// the support ask knows whether this account already supports TrainPane.
    @Published private var accessCheck: AccessCheck? = AccessCheck.load()
    /// Moved on every hour, so the support ask comes back without a relaunch.
    @Published private var now = Date()
    /// When the athlete last closed the support ask with Not now.
    @Published private var supportAskDismissedAt = UserDefaults.standard.object(forKey: "supportAskDismissedAt") as? Date
    /// When this install first ran a version with the trial: signed out, the trial runs
    /// for `localTrial` from then. A soft check, kept on this Mac only.
    private let firstLaunch: Date = {
        if let date = UserDefaults.standard.object(forKey: "firstLaunchAt") as? Date { return date }
        let date = Date()
        UserDefaults.standard.set(date, forKey: "firstLaunchAt")
        return date
    }()

    private let config: AccountConfig?
    private var accessToken: String?
    private var accessExpiry = Date.distantPast
    private var jobPoll: Task<Void, Never>?

    init() {
        config = AccountConfig.load()
        if config == nil {
            state = .notConfigured
        } else {
            state = RefreshTokenStore.read() == nil ? .signedOut : .signedIn
        }
        if state == .signedIn { Task { await reload() } }
        Task { [weak self] in
            while true {
                try? await Task.sleep(nanoseconds: 3_600_000_000_000)
                guard let self else { return }
                self.now = Date()
                if self.state == .signedIn { try? await self.loadUser() }
            }
        }
    }

    var stravaConnected: Bool { user?.strava.connected == true }
    var webhookConfigured: Bool { user?.webhook?.configured == true }
    var stravaFull: Bool { user?.strava.full == true }
    var stravaWaitlisted: Bool { user?.strava.waitlisted == true }

    // MARK: Trial and support

    /// Paying is optional (decided 2026-11-22): once the 30-day trial is over and the
    /// account isn't subscribed, the app asks for support on a screen the athlete can close
    /// with Not now, and asks again a week later. Nothing is ever locked. See
    /// `docs/platform.md`, "Free trial and payments".
    static let localTrial: TimeInterval = 30 * 24 * 60 * 60
    static let askAgainAfter: TimeInterval = 7 * 24 * 60 * 60

    /// Whether the trial is over without a subscription: the API decides when signed in;
    /// signed out, it's 30 days from the first launch.
    var trialOverUnpaid: Bool {
        switch state {
        case .notConfigured: return false
        case .signedOut: return now.timeIntervalSince(firstLaunch) >= Self.localTrial
        case .signedIn: return accessCheck?.status == "expired"
        }
    }

    /// Whether to show the support ask now.
    var shouldAskForSupport: Bool {
        guard trialOverUnpaid else { return false }
        guard let dismissed = supportAskDismissedAt else { return true }
        return now.timeIntervalSince(dismissed) >= Self.askAgainAfter
    }

    func dismissSupportAsk() {
        let date = Date()
        supportAskDismissedAt = date
        UserDefaults.standard.set(date, forKey: "supportAskDismissedAt")
    }

    /// Opens the account page to subscribe, and closes the ask for now.
    func supportFromAsk() {
        openAccountPage()
        dismissSupportAsk()
    }

    /// Asks the API again, after subscribing on the account page.
    func refreshSupport() {
        guard state == .signedIn else { return }
        now = Date()
        Task { try? await loadUser() }
    }

    private func recordAccess(_ status: String) {
        let check = AccessCheck(status: status, checkedAt: Date())
        accessCheck = check
        check.save()
    }

    // MARK: Sign-in

    func signIn() {
        guard let config else { return }
        run("Signing in…") {
            let verifier = Self.randomURLSafe(32)
            let challenge = Data(SHA256.hash(data: Data(verifier.utf8))).base64URLEncoded
            let state = Self.randomURLSafe(16)
            var components = URLComponents(url: config.authgearEndpoint.appendingPathComponent("oauth2/authorize"), resolvingAgainstBaseURL: false)!
            components.queryItems = [
                URLQueryItem(name: "client_id", value: config.clientID),
                URLQueryItem(name: "redirect_uri", value: AccountConfig.redirectURI),
                URLQueryItem(name: "response_type", value: "code"),
                URLQueryItem(name: "scope", value: "openid offline_access https://authgear.com/scopes/full-access"),
                URLQueryItem(name: "code_challenge", value: challenge),
                URLQueryItem(name: "code_challenge_method", value: "S256"),
                URLQueryItem(name: "state", value: state),
            ]
            let callback = try await WebAuth.shared.start(components.url!)
            let query = URLComponents(url: callback, resolvingAgainstBaseURL: false)?.queryItems ?? []
            guard query.first(where: { $0.name == "state" })?.value == state else {
                throw AccountError.message("Sign-in answer did not match the request")
            }
            guard let code = query.first(where: { $0.name == "code" })?.value else {
                throw AccountError.message(query.first(where: { $0.name == "error_description" })?.value ?? "Sign-in was not completed")
            }
            try await self.tokenRequest([
                "grant_type": "authorization_code",
                "code": code,
                "redirect_uri": AccountConfig.redirectURI,
                "client_id": config.clientID,
                "code_verifier": verifier,
            ])
            self.state = .signedIn
            try await self.loadUser()
            return "Signed in"
        }
    }

    func signOut() {
        revokeRefreshToken()
        clearSession()
        status = "Signed out"
    }

    /// Deletes the TrainPane account: the API revokes Strava and deletes every workout.
    /// The Authgear login stays until the athlete deletes it on Authgear's settings page.
    func deleteAccount() {
        run("Deleting account…") {
            try await self.apiNoContent("DELETE", "api/me")
            self.revokeRefreshToken()
            self.clearSession()
            return "Account deleted. Signing in again starts a new, empty one"
        }
    }

    /// Best effort: the local sign-out happens either way.
    private func revokeRefreshToken() {
        guard let config, let refresh = RefreshTokenStore.read() else { return }
        var request = URLRequest(url: config.authgearEndpoint.appendingPathComponent("oauth2/revoke"))
        request.httpMethod = "POST"
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.httpBody = Self.form(["token": refresh, "client_id": config.clientID])
        Task { _ = try? await URLSession.shared.data(for: request) }
    }

    /// The account page on trainpane.com, where the trial and subscription are managed:
    /// subscribing and billing live there, not in the app.
    func openAccountPage() {
        NSWorkspace.shared.open(URL(string: "https://trainpane.com/account/")!)
    }

    /// Authgear's own account page: password, linked Google login, deleting the login.
    func openLoginSettings() {
        guard let config else { return }
        NSWorkspace.shared.open(config.authgearEndpoint.appendingPathComponent("settings"))
    }

    // MARK: Strava

    /// Asks for a Strava spot while every one is taken. The email lets TrainPane say when
    /// one opens.
    func joinStravaWaitlist() {
        run("Joining the waitlist…") {
            let envelope: UserEnvelope = try await self.api("POST", "api/strava/waitlist", json: ["email": self.email])
            self.user = envelope.user
            return "You're on the Strava waitlist; we'll email you when a spot opens"
        }
    }

    func connectStrava() {
        run("Opening Strava…") {
            let connect: ConnectEnvelope
            do {
                connect = try await self.api("POST", "api/strava/connect")
            } catch {
                // Refused because the spots just filled up: reload so the key turns
                // into the waitlist.
                try? await self.loadUser()
                throw error
            }
            guard let url = URL(string: connect.url) else { throw AccountError.message("Bad connect URL") }
            let callback = try await WebAuth.shared.start(url)
            let outcome = URLComponents(url: callback, resolvingAgainstBaseURL: false)?
                .queryItems?.first(where: { $0.name == "status" })?.value ?? "error"
            try await self.loadUser()
            switch outcome {
            case "connected": return "Strava connected"
            case "denied": return "Strava access was declined"
            case "missing_scope": return "Allow \"upload activities\" on Strava's page to connect"
            case "athlete_in_use": return "That Strava account is linked to another TrainPane account"
            case "expired": return "The Strava page timed out; try again"
            default: return "Strava could not be connected"
            }
        }
    }

    func disconnectStrava() {
        run("Disconnecting Strava…") {
            try await self.apiNoContent("DELETE", "api/strava")
            try await self.loadUser()
            return "Strava disconnected"
        }
    }

    // MARK: Territory

    /// The saved Territory board (the core's snapshot bytes), or nil when there isn't one yet.
    func loadTerritory() async throws -> Data? {
        let envelope: TerritoryEnvelope = try await api("GET", "api/territory")
        guard let board = envelope.board else { return nil }
        guard let data = Data(base64Encoded: board) else { throw AccountError.message("The saved board is unreadable") }
        return data
    }

    func saveTerritory(_ board: Data) async throws {
        _ = try await send("PUT", "api/territory", body: try JSONSerialization.data(withJSONObject: ["board": board.base64EncodedString()]))
    }

    // MARK: FTP

    /// Stores what an FTP test came to on the account, replacing the last one.
    func saveFtp(_ estimate: FtpEstimate) {
        let test = estimate.test == .ramp ? "ramp" : "twentyMinute"
        run(nil) {
            let envelope: UserEnvelope = try await self.api("PUT", "api/me/ftp", json: ["watts": estimate.ftpWatts, "test": test])
            self.user = envelope.user
            return "FTP \(estimate.ftpWatts) W saved to your account"
        }
    }

    // MARK: Workouts

    /// Sends the finished workout, which the API uploads to Strava straight away: pushing
    /// is the athlete's confirmation. Safe to repeat: the API answers a resend of the same
    /// workout with the job it already made.
    func push(_ recording: WorkoutRecording) {
        let payload = recording.payload()
        pushStartedAt = Date()
        run("Sending \(payload.samples.count) samples…") {
            let envelope: JobEnvelope
            do {
                envelope = try await self.api("POST", "api/workouts", body: Data(workoutPayloadJson(payload: payload).utf8))
            } catch {
                Usage.shared.pushResult(ok: false, code: error is URLError ? "unreachable" : "rejected", seconds: nil)
                throw error
            }
            self.track(envelope.job)
            return envelope.job.isUploading ? "Uploading to Strava…" : "Sent"
        }
    }

    /// When the last push went out, for how long Strava took (usage data).
    private var pushStartedAt: Date?

    /// Usage counts, which need no account: they carry a random install ID.
    func sendUsage(_ body: Data) async throws {
        _ = try await send("POST", "api/usage", body: body, authorized: false)
    }

    // MARK: Equipment reports

    /// Sends one workout's equipment report (built by the core). Quietly: a report that
    /// fails is logged, not shown, so it never gets in the way of the push.
    func sendEquipmentReport(_ json: String) {
        Task {
            do {
                _ = try await send("POST", "api/device-reports", body: Data(json.utf8))
                SessionLog.shared.info("equipment", "Sent the equipment report")
            } catch {
                SessionLog.shared.warn("equipment", "Couldn't send the equipment report: \(error.localizedDescription)")
            }
        }
    }

    /// The athlete's own equipment reports, newest first.
    func equipmentReports() async throws -> [EquipmentReportSummary] {
        let envelope: EquipmentReportsEnvelope = try await api("GET", "api/device-reports")
        return envelope.reports
    }

    /// Sends a crash report: as the athlete when signed in, so it is deleted with their
    /// account, and anonymously otherwise.
    func sendCrashReport(_ body: Data) async throws {
        _ = try await send("POST", "api/crash-reports", body: body, authorized: state == .signedIn)
    }

    func forgetJob() {
        jobPoll?.cancel()
        job = nil
    }

    /// Follows an uploading job until Strava has the activity or refuses it.
    private func track(_ newJob: APIJob) {
        job = newJob
        jobPoll?.cancel()
        guard newJob.isUploading else { return }
        jobPoll = Task { [weak self] in
            for _ in 0..<60 {
                try? await Task.sleep(nanoseconds: 3_000_000_000)
                guard let self, !Task.isCancelled else { return }
                guard let envelope: JobEnvelope = try? await self.api("GET", "api/workouts/\(newJob.id)") else { continue }
                self.job = envelope.job
                if envelope.job.status == "complete" || envelope.job.status == "failed" {
                    Usage.shared.pushResult(ok: envelope.job.status == "complete", code: envelope.job.status,
                                            seconds: self.pushStartedAt.map { Date().timeIntervalSince($0) })
                }
                if envelope.job.status == "complete" { self.status = "On Strava"; return }
                if envelope.job.status == "failed" { self.status = "Strava refused it: \(envelope.job.error)"; return }
            }
        }
    }

    // MARK: Plumbing

    private func reload() async {
        do {
            try await loadUser()
        } catch {
            status = error.localizedDescription
        }
    }

    private func loadUser() async throws {
        let envelope: UserEnvelope = try await api("GET", "api/me")
        user = envelope.user
        // An API without billing never asks.
        recordAccess(envelope.user.billing?.status ?? "unknown")
    }

    /// Runs an action with the busy flag up, putting its result or error in `status`.
    private func run(_ working: String?, _ action: @escaping () async throws -> String) {
        if let working { status = working }
        busy = true
        Task {
            defer { busy = false }
            do {
                status = try await action()
            } catch AccountError.cancelled {
                status = ""
            } catch {
                status = error.localizedDescription
                SessionLog.shared.error("account", error.localizedDescription)
            }
        }
    }

    private func clearSession() {
        RefreshTokenStore.delete()
        UserDefaults.standard.removeObject(forKey: "accountEmail")
        accessToken = nil
        accessExpiry = .distantPast
        user = nil
        email = ""
        accessCheck = nil
        AccessCheck.clear()
        forgetJob()
        state = config == nil ? .notConfigured : .signedOut
    }

    private func tokenRequest(_ fields: [String: String]) async throws {
        guard let config else { throw AccountError.message("Not configured") }
        var request = URLRequest(url: config.authgearEndpoint.appendingPathComponent("oauth2/token"))
        request.httpMethod = "POST"
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.httpBody = Self.form(fields)
        let (data, response) = try await URLSession.shared.data(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200,
              let tokens = try? JSONDecoder().decode(TokenResponse.self, from: data) else {
            throw AccountError.message("Authgear refused the sign-in")
        }
        accessToken = tokens.access_token
        accessExpiry = Date().addingTimeInterval(tokens.expires_in - 60)
        if let refresh = tokens.refresh_token { RefreshTokenStore.write(refresh) }
        if let idToken = tokens.id_token, let mail = Self.claim("email", in: idToken) {
            email = mail
            UserDefaults.standard.set(mail, forKey: "accountEmail")
        }
    }

    /// A current access token, refreshed from the Keychain's refresh token when needed.
    private func validAccessToken() async throws -> String {
        if let accessToken, accessExpiry > Date() { return accessToken }
        guard let config, let refresh = RefreshTokenStore.read() else {
            clearSession()
            throw AccountError.message("Sign in to TrainPane")
        }
        do {
            try await tokenRequest(["grant_type": "refresh_token", "refresh_token": refresh, "client_id": config.clientID])
        } catch {
            clearSession()
            throw AccountError.message("Your sign-in expired; sign in again")
        }
        return accessToken!
    }

    private func api<T: Decodable>(_ method: String, _ path: String, json: [String: Any]? = nil, body: Data? = nil) async throws -> T {
        let data = try await send(method, path, body: body ?? json.map { try JSONSerialization.data(withJSONObject: $0) })
        return try JSONDecoder().decode(T.self, from: data)
    }

    private func apiNoContent(_ method: String, _ path: String) async throws {
        _ = try await send(method, path, body: nil)
    }

    private func send(_ method: String, _ path: String, body: Data?, authorized: Bool = true, retried: Bool = false) async throws -> Data {
        guard let config else { throw AccountError.message("Not configured") }
        var request = URLRequest(url: config.apiBase.appendingPathComponent(path))
        request.httpMethod = method
        if authorized {
            request.setValue("Bearer \(try await validAccessToken())", forHTTPHeaderField: "Authorization")
        }
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = body
        }
        let (data, response) = try await URLSession.shared.data(for: request)
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        if code == 401, authorized, !retried {
            // The access token was revoked or expired early: refresh once and retry.
            accessToken = nil
            return try await send(method, path, body: body, retried: true)
        }
        guard (200..<300).contains(code) else {
            let message = (try? JSONDecoder().decode(ErrorEnvelope.self, from: data))?.message
            throw AccountError.message(message ?? "TrainPane answered \(code)")
        }
        return data
    }

    private static func form(_ fields: [String: String]) -> Data {
        var components = URLComponents()
        components.queryItems = fields.map { URLQueryItem(name: $0.key, value: $0.value) }
        // URLComponents leaves "+" alone, which a form body would read as a space.
        return Data((components.percentEncodedQuery ?? "").replacingOccurrences(of: "+", with: "%2B").utf8)
    }

    private static func randomURLSafe(_ bytes: Int) -> String {
        var buffer = [UInt8](repeating: 0, count: bytes)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes, &buffer)
        return Data(buffer).base64URLEncoded
    }

    /// Reads a claim from a JWT's payload for display only; the API verifies tokens itself.
    private static func claim(_ name: String, in jwt: String) -> String? {
        let parts = jwt.split(separator: ".")
        guard parts.count == 3 else { return nil }
        var base64 = parts[1].replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        base64 += String(repeating: "=", count: (4 - base64.count % 4) % 4)
        guard let data = Data(base64Encoded: base64),
              let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        return object[name] as? String
    }
}

/// The API's last word on the trial or subscription, and when it came.
private struct AccessCheck: Codable {
    private static let key = "accessCheck"

    let status: String
    let checkedAt: Date

    static func load() -> AccessCheck? {
        UserDefaults.standard.data(forKey: key).flatMap { try? JSONDecoder().decode(AccessCheck.self, from: $0) }
    }

    func save() {
        if let data = try? JSONEncoder().encode(self) { UserDefaults.standard.set(data, forKey: Self.key) }
    }

    static func clear() {
        UserDefaults.standard.removeObject(forKey: key)
    }
}

private extension Data {
    var base64URLEncoded: String {
        base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }
}

/// Connect Strava, or, while every athlete spot in the beta is taken, the waitlist.
struct StravaConnectKey: View {
    @ObservedObject var account: AccountStore

    var body: some View {
        if account.stravaWaitlisted {
            Text("ON THE STRAVA WAITLIST")
                .font(Theme.pixel(9, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkMuted)
        } else if account.stravaFull {
            ChromeButton(title: "Join Strava waitlist", glyph: "⧗", tint: Color(hex: 0xFF8A3D)) { account.joinStravaWaitlist() }
        } else {
            ConnectWithStravaButton { account.connectStrava() }
        }
    }
}

/// Strava's own "Connect with Strava" button, unmodified, as its brand guidelines ask: the
/// orange file from developers.strava.com (Assets/ConnectWithStrava.png and @2x), 48 points
/// tall. It starts the same connect flow, which ends on strava.com/oauth/authorize.
struct ConnectWithStravaButton: View {
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            if let image = NSImage(named: "ConnectWithStrava") {
                Image(nsImage: image)
                    .resizable()
                    .interpolation(.high)
                    .frame(width: 237, height: 48)
            } else {
                // Only if the bundle lost the file: still say what it does.
                ChromeLabel(title: "Connect with Strava", glyph: "⇪", tint: Color(hex: 0xFC5200))
            }
        }
        .buttonStyle(.plain)
        .help("Connect with Strava")
        .accessibilityLabel("Connect with Strava")
    }
}
