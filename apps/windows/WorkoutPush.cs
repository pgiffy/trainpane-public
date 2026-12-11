using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using uniffi.trainpane;

namespace Trainpane;

// Recording, the summary and the payload's JSON shape live in the Rust core
// (`WorkoutRecording`, `WorkoutPayloadJson`) so every app sends the same ingest contract.

/// <summary>
/// The webhook a finished workout is posted to, and an optional bearer token. Read from
/// push.json in the config folder, overridable by environment variables so a harness can
/// point at a local backend.
/// </summary>
sealed record PushConfig(Uri Endpoint, string Token)
{
    public static string FilePath => Path.Combine(AppPaths.Config, "push.json");

    public static PushConfig? Load()
    {
        var endpoint = Environment.GetEnvironmentVariable("TRAINPANE_PUSH_ENDPOINT");
        var token = Environment.GetEnvironmentVariable("TRAINPANE_PUSH_TOKEN");
        if (endpoint != null && Uri.TryCreate(endpoint, UriKind.Absolute, out var url)) return new PushConfig(url, token ?? "");
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = file.RootElement;
            if (Uri.TryCreate(root.GetProperty("endpoint").GetString(), UriKind.Absolute, out var configured))
            {
                var configuredToken = root.TryGetProperty("token", out var value) ? value.GetString() : null;
                return new PushConfig(configured, configuredToken ?? "");
            }
        }
        catch
        {
            // No file, or not the shape above: not configured.
        }
        return null;
    }
}

/// <summary>Posts a recorded workout, as JSON, to the webhook.</summary>
sealed class WorkoutPushClient
{
    public static string NotConfiguredMessage => $"No push config — write {PushConfig.FilePath}";

    private static readonly HttpClient Http = new();
    private readonly PushConfig config;

    public WorkoutPushClient(PushConfig config) => this.config = config;

    public async Task<string> Send(WorkoutPushPayload payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config.Endpoint)
        {
            Content = new StringContent(TrainpaneMethods.WorkoutPayloadJson(payload), Encoding.UTF8, "application/json"),
        };
        if (config.Token.Length > 0) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.Token);
        using var response = await Http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            string? message = null;
            try { message = JsonDocument.Parse(body).RootElement.GetProperty("message").GetString(); } catch { }
            throw new InvalidOperationException($"Webhook refused it ({(int)response.StatusCode}): {message ?? "no message"}");
        }
        return $"Sent to {config.Endpoint.Host}";
    }
}
