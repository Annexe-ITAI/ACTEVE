using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;

namespace EAN.Client.Avalonia.Authentication;

internal static class EveSsoDesktop
{
    private const string Callback = "http://127.0.0.1:18743/callback/";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };

    internal sealed record SsoTokens(string AccessToken, string? RefreshToken);

    // Used by additional-character linking, which does not persist credentials.
    public static async Task<string> SignInAsync(string clientId) =>
        (await SignInWithTokensAsync(clientId)).AccessToken;

    // Callback must match the redirect URI registered in the EVE developer portal.
    public static async Task<SsoTokens> SignInWithTokensAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("Enter your EVE SSO Client ID.");
        string state = B64(RandomNumberGenerator.GetBytes(32));
        string verifier = B64(RandomNumberGenerator.GetBytes(32));
        string challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string url = "https://login.eveonline.com/v2/oauth/authorize?" + Encode(new Dictionary<string, string>
        {
            ["response_type"] = "code", ["redirect_uri"] = Callback, ["client_id"] = clientId.Trim(),
            ["scope"] = "", ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256"
        });
        using var listener = new HttpListener();
        listener.Prefixes.Add(Callback);
        // Must bind before opening the browser. Report listener failures separately.
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            string reason = ex.NativeErrorCode switch
            {
                5 => "The operating system denied access to the callback listener.",
                32 or 183 or 10048 => "The callback port or URL is already in use. Close any other ACTEVE sign-in attempt or application using port 18743, then retry.",
                _ => "The operating system could not start the callback listener. Check whether port 18743 is available."
            };
            throw new InvalidOperationException($"EVE sign-in could not start on {Callback}. {reason} (OS error {ex.NativeErrorCode}).", ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        // A closed browser does not send a callback. Cancel or time out locally.
        // Ignore stale callbacks from an earlier attempt rather than consuming this attempt.
        using var callbackDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callbackDeadline.CancelAfter(TimeSpan.FromMinutes(2));
        string? code = null;
        try
        {
            while (true)
            {
                var incoming = await listener.GetContextAsync().WaitAsync(callbackDeadline.Token);
                var query = incoming.Request.QueryString;
                string receivedState = query["state"] ?? "";
                bool stateValid = receivedState.Length == state.Length &&
                    CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(receivedState), Encoding.ASCII.GetBytes(state));
                code = stateValid ? query["code"] : null;
                string html = stateValid && !string.IsNullOrEmpty(code)
                    ? "<h2>ACTEVE sign-in received</h2><p>Return to the ACTEVE application.</p>"
                    : "<h2>ACTEVE sign-in rejected</h2><p>Invalid, expired or cancelled login.</p>";
                byte[] page = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><meta charset='utf-8'><body style='font-family:Segoe UI;background:#191919;color:#eee;padding:40px'>" + html + "</body></html>");
                try
                {
                    incoming.Response.StatusCode = stateValid ? 200 : 400;
                    incoming.Response.ContentType = "text/html; charset=utf-8";
                    incoming.Response.ContentLength64 = page.Length;
                    await incoming.Response.OutputStream.WriteAsync(page.AsMemory(), callbackDeadline.Token);
                }
                catch (System.IO.IOException) { } // Browser may close before reading the page.
                catch (HttpListenerException) { }
                finally { incoming.Response.Close(); }
                if (stateValid) break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("EVE sign-in timed out. Please try again.");
        }
        finally { listener.Stop(); }
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(code)) throw new UnauthorizedAccessException("EVE sign-in was cancelled.");

        using var reply = await Http.PostAsync("https://login.eveonline.com/v2/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code,
            ["client_id"] = clientId.Trim(), ["code_verifier"] = verifier
        }), cancellationToken);
        if (!reply.IsSuccessStatusCode)
            throw new InvalidOperationException("EVE SSO token exchange failed (HTTP " + (int)reply.StatusCode + ").");
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellationToken));
        return ReadTokens(json.RootElement);
    }

    public static async Task<SsoTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
            throw new ArgumentException("Missing saved EVE sign-in credentials.");
        using var reply = await Http.PostAsync("https://login.eveonline.com/v2/oauth/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = clientId
            }), cancellationToken);
        if (!reply.IsSuccessStatusCode)
        {
            // Only an explicit invalid_grant response proves the saved token is unusable.
            if (reply.StatusCode == HttpStatusCode.BadRequest || reply.StatusCode == HttpStatusCode.Unauthorized)
            {
                try
                {
                    using var error = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellationToken));
                    if (error.RootElement.TryGetProperty("error", out var code) && code.GetString() == "invalid_grant")
                        throw new RefreshRejectedException();
                }
                catch (JsonException) { }
            }
            throw new HttpRequestException($"EVE session renewal failed (HTTP {(int)reply.StatusCode}).");
        }
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cancellationToken));
        return ReadTokens(json.RootElement);
    }

    internal sealed class RefreshRejectedException : UnauthorizedAccessException
    {
        public RefreshRejectedException() : base("EVE refresh credential rejected.") { }
    }

    private static SsoTokens ReadTokens(JsonElement json)
    {
        string access = json.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("No EVE access token was returned.");
        string? refresh = json.TryGetProperty("refresh_token", out var token)
            ? token.GetString() : null;
        return new SsoTokens(access, refresh);
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Encode(Dictionary<string, string> values) =>
        string.Join("&", values.Select(kvp => Uri.EscapeDataString(kvp.Key) + "=" + Uri.EscapeDataString(kvp.Value)));
}
