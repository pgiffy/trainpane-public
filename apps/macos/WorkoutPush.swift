import Foundation

// Recording, the summary and the payload's JSON shape live in the Rust core
// (`WorkoutRecording`, `workoutPayloadJson`) so every app sends the same ingest contract.

// MARK: - Transport

/// The webhook a finished workout is posted to, and an optional bearer token. Read from
/// `~/.config/trainpane/push.json`, overridable by environment variables so the
/// harness can point at a local backend.
struct PushConfig {
    let endpoint: URL
    let token: String

    private struct File: Decodable {
        let endpoint: String
        let token: String?
    }

    static func load() -> PushConfig? {
        let environment = ProcessInfo.processInfo.environment
        if let endpoint = environment["TRAINPANE_PUSH_ENDPOINT"], let url = URL(string: endpoint) {
            return PushConfig(endpoint: url, token: environment["TRAINPANE_PUSH_TOKEN"] ?? "")
        }
        let path = AppPaths.config.appendingPathComponent("push.json")
        guard let data = try? Data(contentsOf: path),
              let file = try? JSONDecoder().decode(File.self, from: data),
              let url = URL(string: file.endpoint) else { return nil }
        return PushConfig(endpoint: url, token: file.token ?? "")
    }
}

enum WorkoutPushError: LocalizedError {
    case notConfigured
    case rejected(status: Int, message: String)

    var errorDescription: String? {
        switch self {
        case .notConfigured:
            return "No push config — write ~/.config/trainpane/push.json"
        case let .rejected(status, message):
            return "Webhook refused it (\(status)): \(message)"
        }
    }
}

/// Posts a recorded workout, as JSON, to the webhook.
struct WorkoutPushClient {
    let config: PushConfig
    var session: URLSession = .shared

    func send(_ payload: WorkoutPushPayload) async throws -> String {
        var request = URLRequest(url: config.endpoint)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if !config.token.isEmpty { request.setValue("Bearer \(config.token)", forHTTPHeaderField: "Authorization") }
        request.httpBody = Data(workoutPayloadJson(payload: payload).utf8)

        let (data, response) = try await session.data(for: request)
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(code) else {
            let message = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["message"] as? String
            throw WorkoutPushError.rejected(status: code, message: message ?? "no message")
        }
        return "Sent to \(config.endpoint.host ?? config.endpoint.absoluteString)"
    }
}
