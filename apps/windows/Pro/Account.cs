using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using uniffi.trainpane;

namespace Trainpane;

// The TrainPane account: Authgear sign-in (email and password, or Google, on Authgear's
// hosted page), the Strava connection, and pushing workouts to the TrainPane API, which
// uploads them to Strava. See docs/platform.md and backend/.
//
// Sign-in is OAuth authorization code + PKCE in a sign-in window: the app is a public
// client and holds no secret. The refresh token is kept encrypted for this Windows user
// (DPAPI); access tokens only in memory.

/// <summary>
/// Where the Authgear project and the API are. The production values are built in; each
/// can be overridden by an environment variable or by account.json in the config folder
/// (<c>{"authgearEndpoint", "clientId", "apiUrl"}</c>, any subset).
/// </summary>
sealed record AccountConfig(Uri AuthgearEndpoint, string ClientId, Uri ApiBase)
{
    public const string RedirectScheme = "trainpane";
    public const string RedirectUri = "trainpane://oauth-callback";

    private const string BuiltInAuthgearEndpoint = "https://trainpane.authgear.cloud";
    private const string BuiltInClientId = "8aeae66fb1d40eb3";
    private const string BuiltInApiUrl = "https://api.trainpane.com";

    public static string FilePath => Path.Combine(AppPaths.Config, "account.json");

    public static AccountConfig? Load()
    {
        string? fileEndpoint = null, fileClient = null, fileApi = null;
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = file.RootElement;
            if (root.TryGetProperty("authgearEndpoint", out var endpoint)) fileEndpoint = endpoint.GetString();
            if (root.TryGetProperty("clientId", out var client)) fileClient = client.GetString();
            if (root.TryGetProperty("apiUrl", out var api)) fileApi = api.GetString();
        }
        catch
        {
            // No file: the built-in values.
        }
        var env = Environment.GetEnvironmentVariables();
        string? Env(string name) => env[name] as string;
        if (!Uri.TryCreate(Env("TRAINPANE_AUTHGEAR_ENDPOINT") ?? fileEndpoint ?? BuiltInAuthgearEndpoint, UriKind.Absolute, out var authgear)) return null;
        if (!Uri.TryCreate(Env("TRAINPANE_API_URL") ?? fileApi ?? BuiltInApiUrl, UriKind.Absolute, out var apiBase)) return null;
        return new AccountConfig(authgear, Env("TRAINPANE_AUTHGEAR_CLIENT_ID") ?? fileClient ?? BuiltInClientId, apiBase);
    }

    public Uri Authgear(string path) => new(AuthgearEndpoint, path);
    public Uri Api(string path) => new(new Uri(ApiBase.ToString().TrimEnd('/') + "/"), path);
}

/// <summary>The Authgear refresh token, the one long-lived credential the app keeps, encrypted for this Windows user.</summary>
static class RefreshTokenStore
{
    private static string FilePath => Path.Combine(AppPaths.Local, "authgear-refresh-token.bin");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("com.trainpane.Trainpane");

    public static string? Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return null;
        }
    }

    public static void Write(string token)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Local);
            File.WriteAllBytes(FilePath, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("account", $"Saving the sign-in failed: {error.Message}");
        }
    }

    public static void Delete()
    {
        try { File.Delete(FilePath); } catch { }
    }
}

sealed class AccountException : Exception
{
    public AccountException(string message, bool cancelled = false) : base(message) => Cancelled = cancelled;
    public bool Cancelled { get; }
}

/// <summary>Full: every athlete spot in the beta is taken. Waitlisted: asked for a spot while it was full.</summary>
sealed record ApiStrava(
    [property: JsonPropertyName("connected")] bool Connected,
    [property: JsonPropertyName("athleteName")] string? AthleteName,
    [property: JsonPropertyName("full")] bool? Full = null,
    [property: JsonPropertyName("waitlisted")] bool? Waitlisted = null);

/// Set up on trainpane.com/account; null from an older API.
sealed record ApiWebhook([property: JsonPropertyName("configured")] bool Configured);

/// <summary>The last FTP test's result; null before the first, or from an older API.</summary>
sealed record ApiFtp(
    [property: JsonPropertyName("watts")] int Watts,
    [property: JsonPropertyName("test")] string Test);

/// <summary>
/// The free trial or subscription, worked out by the API (backend/src/billing.js); null
/// from an older API. Status: trialing, active, past_due or expired.
/// </summary>
sealed record ApiBilling([property: JsonPropertyName("status")] string Status);

sealed record ApiUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("strava")] ApiStrava Strava,
    [property: JsonPropertyName("webhook")] ApiWebhook? Webhook = null,
    [property: JsonPropertyName("ftp")] ApiFtp? Ftp = null,
    [property: JsonPropertyName("billing")] ApiBilling? Billing = null);

sealed record ApiJob(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("workoutId")] string WorkoutId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("stravaActivityUrl")] string? StravaActivityUrl)
{
    public bool IsUploading => Status is "approved" or "processing";
}

enum AccountState { NotConfigured, SignedOut, SignedIn }

/// <summary>The API's last word on the trial or subscription, and when it came.</summary>
sealed record AccessCheck(string Status, DateTime CheckedAt);

sealed class AccountStore
{
    private static readonly HttpClient Http = new();

    public event Action? Changed;

    public AccountState State { get; private set; }
    public string Email { get; private set; } = Settings.GetString("accountEmail");
    public ApiUser? User { get; private set; }
    public bool Busy { get; private set; }
    public ApiJob? Job { get; private set; }

    private string status = "";
    /// <summary>The latest outcome, shown in the Account and Push popovers.</summary>
    public string Status
    {
        get => status;
        set
        {
            if (status == value) return;
            status = value;
            if (value.Length > 0) SessionLog.Shared.Info("account", value);
            Changed?.Invoke();
        }
    }

    /// <summary>The account's last answer about its trial or subscription, kept across launches so the support ask knows whether this account already supports TrainPane.</summary>
    private AccessCheck? accessCheck = Settings.Get<AccessCheck>(AccessCheckKey);
    private const string AccessCheckKey = "accessCheck";
    public static readonly TimeSpan LocalTrial = TimeSpan.FromDays(30);
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromDays(7);

    /// <summary>When the athlete last closed the support ask with Not now.</summary>
    private DateTime? supportAskDismissedAt = Settings.Get<DateTime?>("supportAskDismissedAt");

    /// <summary>When this install first ran a version with the trial: signed out, the trial runs for LocalTrial from then. A soft check, kept on this PC only.</summary>
    private readonly DateTime firstLaunch = Settings.Get<DateTime?>("firstLaunchAt") ?? RecordFirstLaunch();

    private static DateTime RecordFirstLaunch()
    {
        var now = DateTime.UtcNow;
        Settings.Set("firstLaunchAt", now);
        return now;
    }

    private readonly AccountConfig? config;
    private string? accessToken;
    private DateTime accessExpiry = DateTime.MinValue;
    private CancellationTokenSource? jobPoll;
    public Window? Owner;

    public AccountStore()
    {
        config = AccountConfig.Load();
        State = config == null ? AccountState.NotConfigured : RefreshTokenStore.Read() == null ? AccountState.SignedOut : AccountState.SignedIn;
        if (State == AccountState.SignedIn) _ = Reload();
        _ = CheckHourly();
    }

    public bool StravaConnected => User?.Strava.Connected == true;
    public bool WebhookConfigured => User?.Webhook?.Configured == true;
    public bool StravaFull => User?.Strava.Full == true;
    public bool StravaWaitlisted => User?.Strava.Waitlisted == true;

    // MARK: Trial and support

    /// <summary>
    /// Paying is optional (decided 2026-11-22): once the 30-day trial is over and the account
    /// isn't subscribed, the app asks for support on a screen the athlete can close with Not
    /// now, and asks again a week later. Nothing is ever locked. See docs/platform.md, "Free
    /// trial and payments".
    /// </summary>
    public bool TrialOverUnpaid => State switch
    {
        AccountState.NotConfigured => false,
        AccountState.SignedOut => DateTime.UtcNow - firstLaunch >= LocalTrial,
        _ => accessCheck?.Status == "expired",
    };

    /// <summary>Whether to show the support ask now.</summary>
    public bool ShouldAskForSupport =>
        TrialOverUnpaid && (supportAskDismissedAt is not DateTime dismissed || DateTime.UtcNow - dismissed >= AskAgainAfter);

    public void DismissSupportAsk()
    {
        supportAskDismissedAt = DateTime.UtcNow;
        Settings.Set("supportAskDismissedAt", supportAskDismissedAt);
        Changed?.Invoke();
    }

    /// <summary>Opens the account page to subscribe, and closes the ask for now.</summary>
    public void SupportFromAsk()
    {
        OpenAccountPage();
        DismissSupportAsk();
    }

    /// <summary>Asks the API again, after subscribing on the account page.</summary>
    public async void RefreshSupport()
    {
        if (State != AccountState.SignedIn) return;
        try { await LoadUser(); } catch { /* offline: ask on the last answer */ }
        Changed?.Invoke();
    }

    /// <summary>Every hour, so the support ask comes back without a relaunch.</summary>
    private async Task CheckHourly()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromHours(1));
            if (State == AccountState.SignedIn)
            {
                try { await LoadUser(); } catch { /* offline: ask on the last answer */ }
            }
            Changed?.Invoke();
        }
    }

    private void RecordAccess(string status)
    {
        accessCheck = new AccessCheck(status, DateTime.UtcNow);
        Settings.Set(AccessCheckKey, accessCheck);
    }

    // MARK: Sign-in

    public void SignIn()
    {
        if (config is not AccountConfig cfg) return;
        Run("Signing in…", async () =>
        {
            var verifier = RandomUrlSafe(32);
            var challenge = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
            var state = RandomUrlSafe(16);
            var query = Form(new()
            {
                ["client_id"] = cfg.ClientId,
                ["redirect_uri"] = AccountConfig.RedirectUri,
                ["response_type"] = "code",
                ["scope"] = "openid offline_access https://authgear.com/scopes/full-access",
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["state"] = state,
            });
            var callback = await WebAuth.Start(Owner, new Uri(cfg.Authgear("oauth2/authorize") + "?" + query), "Sign in to TrainPane");
            var answer = ParseQuery(callback);
            if (answer.GetValueOrDefault("state") != state) throw new AccountException("Sign-in answer did not match the request");
            if (answer.GetValueOrDefault("code") is not string code)
            {
                throw new AccountException(answer.GetValueOrDefault("error_description") ?? "Sign-in was not completed");
            }
            await TokenRequest(new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = AccountConfig.RedirectUri,
                ["client_id"] = cfg.ClientId,
                ["code_verifier"] = verifier,
            });
            State = AccountState.SignedIn;
            await LoadUser();
            return "Signed in";
        });
    }

    public void SignOut()
    {
        RevokeRefreshToken();
        ClearSession();
        Status = "Signed out";
    }

    /// <summary>
    /// Deletes the TrainPane account: the API revokes Strava and deletes every workout. The
    /// Authgear login stays until the athlete deletes it on Authgear's settings page.
    /// </summary>
    public void DeleteAccount()
    {
        Run("Deleting account…", async () =>
        {
            await Send(HttpMethod.Delete, "api/me", null);
            RevokeRefreshToken();
            ClearSession();
            return "Account deleted. Signing in again starts a new, empty one";
        });
    }

    /// <summary>Best effort: the local sign-out happens either way.</summary>
    private void RevokeRefreshToken()
    {
        if (config is not AccountConfig cfg || RefreshTokenStore.Read() is not string refresh) return;
        var body = new StringContent(Form(new() { ["token"] = refresh, ["client_id"] = cfg.ClientId }), Encoding.UTF8, "application/x-www-form-urlencoded");
        _ = Http.PostAsync(cfg.Authgear("oauth2/revoke"), body).ContinueWith(_ => { });
    }

    /// <summary>Authgear's own account page: password, linked Google login, deleting the login.</summary>
    /// <summary>The account page on trainpane.com, where the trial and subscription are managed: subscribing and billing live there, not in the app.</summary>
    public void OpenAccountPage() => Shell.Open("https://trainpane.com/account/");

    public void OpenLoginSettings()
    {
        if (config is AccountConfig cfg) Shell.Open(cfg.Authgear("settings").ToString());
    }

    // MARK: Strava

    /// <summary>Asks for a Strava spot while every one is taken; the email lets TrainPane say when one opens.</summary>
    public void JoinStravaWaitlist()
    {
        Run("Joining the waitlist…", async () =>
        {
            await Send(HttpMethod.Post, "api/strava/waitlist", JsonSerializer.Serialize(new { email = Email }));
            await LoadUser();
            return "You're on the Strava waitlist; we'll email you when a spot opens";
        });
    }

    public void ConnectStrava()
    {
        Run("Opening Strava…", async () =>
        {
            string body;
            try
            {
                body = await Send(HttpMethod.Post, "api/strava/connect", null);
            }
            catch
            {
                // Refused because the spots just filled up: reload so the key turns into the waitlist.
                try { await LoadUser(); } catch { /* the original error says enough */ }
                throw;
            }
            using var connect = JsonDocument.Parse(body);
            if (!Uri.TryCreate(connect.RootElement.GetProperty("url").GetString(), UriKind.Absolute, out var url)) throw new AccountException("Bad connect URL");
            var callback = await WebAuth.Start(Owner, url, "Connect Strava");
            var outcome = ParseQuery(callback).GetValueOrDefault("status") ?? "error";
            await LoadUser();
            return outcome switch
            {
                "connected" => "Strava connected",
                "denied" => "Strava access was declined",
                "missing_scope" => "Allow \"upload activities\" on Strava's page to connect",
                "athlete_in_use" => "That Strava account is linked to another TrainPane account",
                "expired" => "The Strava page timed out; try again",
                _ => "Strava could not be connected",
            };
        });
    }

    public void DisconnectStrava()
    {
        Run("Disconnecting Strava…", async () =>
        {
            await Send(HttpMethod.Delete, "api/strava", null);
            await LoadUser();
            return "Strava disconnected";
        });
    }

    // MARK: FTP

    /// <summary>Stores what an FTP test came to on the account, replacing the last one.</summary>
    public void SaveFtp(FtpEstimate estimate)
    {
        var test = estimate.Test == FtpTest.Ramp ? "ramp" : "twentyMinute";
        Run(null, async () =>
        {
            using var document = JsonDocument.Parse(await Send(HttpMethod.Put, "api/me/ftp", JsonSerializer.Serialize(new { watts = estimate.FtpWatts, test })));
            User = document.RootElement.GetProperty("user").Deserialize<ApiUser>();
            return $"FTP {estimate.FtpWatts} W saved to your account";
        });
    }

    // MARK: Workouts

    /// <summary>
    /// Sends the finished workout, which the API uploads to Strava straight away: pushing is
    /// the athlete's confirmation. Safe to repeat: a resend gets the job already made.
    /// </summary>
    public void Push(WorkoutRecording recording)
    {
        var payload = recording.Payload();
        pushStartedAt = DateTime.UtcNow;
        Run($"Sending {payload.Samples.Length} samples…", async () =>
        {
            string body;
            try
            {
                body = await Send(HttpMethod.Post, "api/workouts", TrainpaneMethods.WorkoutPayloadJson(payload));
            }
            catch (Exception error)
            {
                Usage.PushResult(false, error is HttpRequestException ? "unreachable" : "rejected", null);
                throw;
            }
            var job = ReadJob(body);
            Track(job);
            return job.IsUploading ? "Uploading to Strava…" : "Sent";
        });
    }

    /// <summary>When the last push went out, for how long Strava took (usage data).</summary>
    private DateTime? pushStartedAt;

    /// <summary>Usage counts, which need no account: they carry a random install ID.</summary>
    public Task SendUsage(string json) => Send(HttpMethod.Post, "api/usage", json, authorized: false);

    // MARK: Equipment reports

    /// <summary>Sends one workout's equipment report (built by the core). Quietly: a failure is logged, never in the way of the push.</summary>
    public async void SendEquipmentReport(string json)
    {
        try
        {
            await Send(HttpMethod.Post, "api/device-reports", json);
            SessionLog.Shared.Info("equipment", "Sent the equipment report");
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("equipment", $"Couldn't send the equipment report: {error.Message}");
        }
    }

    /// <summary>The athlete's own equipment reports, newest first, as the API's JSON.</summary>
    public async Task<JsonElement[]> EquipmentReports()
    {
        using var document = JsonDocument.Parse(await Send(HttpMethod.Get, "api/device-reports", null));
        return document.RootElement.GetProperty("reports").EnumerateArray().Select(report => report.Clone()).ToArray();
    }

    /// <summary>The saved Territory board (the core's snapshot bytes), or null when there isn't one yet.</summary>
    public async Task<byte[]?> LoadTerritory()
    {
        using var document = JsonDocument.Parse(await Send(HttpMethod.Get, "api/territory", null));
        var board = document.RootElement.GetProperty("board");
        return board.ValueKind == JsonValueKind.String ? Convert.FromBase64String(board.GetString()!) : null;
    }

    public Task SaveTerritory(byte[] board) =>
        Send(HttpMethod.Put, "api/territory", JsonSerializer.Serialize(new { board = Convert.ToBase64String(board) }));

    /// <summary>Sends a crash report: as the athlete when signed in, so it is deleted with their account, else anonymously.</summary>
    public Task SendCrashReport(string body) => Send(HttpMethod.Post, "api/crash-reports", body, authorized: State == AccountState.SignedIn);

    public void ForgetJob()
    {
        jobPoll?.Cancel();
        Job = null;
        Changed?.Invoke();
    }

    /// <summary>Follows an uploading job until Strava has the activity or refuses it.</summary>
    private async void Track(ApiJob job)
    {
        Job = job;
        jobPoll?.Cancel();
        Changed?.Invoke();
        if (!job.IsUploading) return;
        var cancel = jobPoll = new CancellationTokenSource();
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try { await Task.Delay(3000, cancel.Token); } catch (TaskCanceledException) { return; }
            ApiJob latest;
            try
            {
                latest = ReadJob(await Send(HttpMethod.Get, $"api/workouts/{job.Id}", null));
            }
            catch
            {
                continue;
            }
            if (cancel.IsCancellationRequested) return;
            Job = latest;
            if (latest.Status == "complete") Status = "On Strava";
            else if (latest.Status == "failed") Status = $"Strava refused it: {latest.Error}";
            Changed?.Invoke();
            if (latest.Status is "complete" or "failed")
            {
                Usage.PushResult(latest.Status == "complete", latest.Status, pushStartedAt is DateTime started ? (DateTime.UtcNow - started).TotalSeconds : null);
                return;
            }
        }
    }

    private static ApiJob ReadJob(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("job").Deserialize<ApiJob>() ?? throw new AccountException("TrainPane answered without a job");
    }

    // MARK: Plumbing

    private async Task Reload()
    {
        try
        {
            await LoadUser();
        }
        catch (Exception error)
        {
            Status = error.Message;
        }
    }

    private async Task LoadUser()
    {
        using var document = JsonDocument.Parse(await Send(HttpMethod.Get, "api/me", null));
        User = document.RootElement.GetProperty("user").Deserialize<ApiUser>();
        // An API without billing has nothing to enforce.
        RecordAccess(User?.Billing?.Status ?? "unknown");
        Changed?.Invoke();
    }

    /// <summary>Runs an action with the busy flag up, putting its result or error in Status.</summary>
    private async void Run(string? working, Func<Task<string>> action)
    {
        if (working != null) Status = working;
        Busy = true;
        Changed?.Invoke();
        try
        {
            Status = await action();
        }
        catch (AccountException error) when (error.Cancelled)
        {
            Status = "";
        }
        catch (Exception error)
        {
            Status = error.Message;
            SessionLog.Shared.Error("account", error.Message);
        }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    private void ClearSession()
    {
        RefreshTokenStore.Delete();
        Settings.Remove("accountEmail");
        accessToken = null;
        accessExpiry = DateTime.MinValue;
        User = null;
        Email = "";
        accessCheck = null;
        Settings.Remove(AccessCheckKey);
        jobPoll?.Cancel();
        Job = null;
        State = config == null ? AccountState.NotConfigured : AccountState.SignedOut;
        Changed?.Invoke();
    }

    private async Task TokenRequest(Dictionary<string, string> fields)
    {
        if (config is not AccountConfig cfg) throw new AccountException("Not configured");
        using var response = await Http.PostAsync(cfg.Authgear("oauth2/token"),
            new StringContent(Form(fields), Encoding.UTF8, "application/x-www-form-urlencoded"));
        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.OK) throw new AccountException("Authgear refused the sign-in");
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        accessToken = root.GetProperty("access_token").GetString();
        accessExpiry = DateTime.UtcNow.AddSeconds(root.GetProperty("expires_in").GetDouble() - 60);
        if (root.TryGetProperty("refresh_token", out var refresh) && refresh.GetString() is string token) RefreshTokenStore.Write(token);
        if (root.TryGetProperty("id_token", out var id) && id.GetString() is string idToken && Claim("email", idToken) is string mail)
        {
            Email = mail;
            Settings.Set("accountEmail", mail);
        }
    }

    /// <summary>A current access token, refreshed from the stored refresh token when needed.</summary>
    private async Task<string> ValidAccessToken()
    {
        if (accessToken != null && accessExpiry > DateTime.UtcNow) return accessToken;
        if (config is not AccountConfig cfg || RefreshTokenStore.Read() is not string refresh)
        {
            ClearSession();
            throw new AccountException("Sign in to TrainPane");
        }
        try
        {
            await TokenRequest(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = cfg.ClientId });
        }
        catch
        {
            ClearSession();
            throw new AccountException("Your sign-in expired; sign in again");
        }
        return accessToken!;
    }

    private async Task<string> Send(HttpMethod method, string path, string? json, bool authorized = true, bool retried = false)
    {
        if (config is not AccountConfig cfg) throw new AccountException("Not configured");
        using var request = new HttpRequestMessage(method, cfg.Api(path));
        if (authorized) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await ValidAccessToken());
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Unauthorized && authorized && !retried)
        {
            // The access token was revoked or expired early: refresh once and retry.
            accessToken = null;
            return await Send(method, path, json, authorized, retried: true);
        }
        if (!response.IsSuccessStatusCode)
        {
            string? message = null;
            try { message = JsonDocument.Parse(body).RootElement.GetProperty("message").GetString(); } catch { }
            throw new AccountException(message ?? $"TrainPane answered {(int)response.StatusCode}");
        }
        return body;
    }

    private static string Form(Dictionary<string, string> fields) =>
        string.Join("&", fields.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Dictionary<string, string> ParseQuery(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .GroupBy(part => Uri.UnescapeDataString(part[0]))
            .ToDictionary(group => group.Key, group => Uri.UnescapeDataString((group.First().ElementAtOrDefault(1) ?? "").Replace('+', ' ')));

    private static string RandomUrlSafe(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Reads a claim from a JWT's payload for display only; the API verifies tokens itself.</summary>
    private static string? Claim(string name, string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;
        var base64 = parts[1].Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(base64));
            return document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// One sign-in window at a time, for Authgear sign-in and for the Strava consent page. Both
/// end on a trainpane:// redirect, which the window catches without the scheme being
/// registered with Windows.
/// </summary>
static class WebAuth
{
    public static async Task<Uri> Start(Window? owner, Uri url, string title)
    {
        var finished = new TaskCompletionSource<Uri>();
        var view = new Microsoft.Web.WebView2.Wpf.WebView2();
        var window = new Window
        {
            Title = title,
            Width = 520,
            Height = 720,
            Owner = owner is { IsVisible: true } ? owner : null,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Theme.Void),
            Content = view,
            Topmost = owner?.Topmost ?? false,
        };
        bool Catch(string uri)
        {
            if (!uri.StartsWith(AccountConfig.RedirectScheme + ":", StringComparison.OrdinalIgnoreCase)) return false;
            finished.TrySetResult(new Uri(uri));
            window.Close();
            return true;
        }
        window.Closed += (_, _) =>
        {
            finished.TrySetException(new AccountException("Cancelled", cancelled: true));
            view.Dispose();
        };
        window.Show();
        try
        {
            var core = await WebViews.Initialize(view);
            core.NavigationStarting += (_, args) =>
            {
                if (Catch(args.Uri)) args.Cancel = true;
            };
            core.LaunchingExternalUriScheme += (_, args) =>
            {
                if (Catch(args.Uri)) args.Cancel = true;
            };
            core.NewWindowRequested += (_, args) =>
            {
                // Links that open a new window (Google's, the terms) stay in this one.
                args.Handled = true;
                core.Navigate(args.Uri);
            };
            core.Navigate(url.ToString());
        }
        catch (Exception error)
        {
            window.Close();
            throw new AccountException(WebViews.RuntimeVersion == null
                ? "Sign-in needs the Microsoft Edge WebView2 Runtime: install it from microsoft.com/edge/webview2"
                : $"Could not open the sign-in window: {error.Message}");
        }
        return await finished.Task;
    }
}
