using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;

namespace KryonDesk.Core.Connectors;

public sealed record OAuthTokenResult(
    bool Success,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    string ErrorMessage);

public sealed record OAuthProviderEndpoints(
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string Scopes,
    bool RequiresClientSecret = false,
    string ExtraAuthQuery = "",
    string RedirectHost = "127.0.0.1",
    string RedirectPath = "/");

// Helper OAuth2 PKCE (S256) portable dengan loopback lokal tanpa dependency pihak ketiga
public static class OAuthPkceHelper
{
    public static (string Verifier, string Challenge) GeneratePkcePair()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var verifier = Base64UrlEncode(bytes);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var challenge = Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    public static string GenerateState()
        => Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

    public static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static string BuildLoopbackRedirectUri(int port, string host = "127.0.0.1", string path = "/")
    {
        var safeHost = string.IsNullOrWhiteSpace(host) ? IPAddress.Loopback.ToString() : host.Trim();
        var safePath = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!safePath.StartsWith('/')) safePath = "/" + safePath;
        if (!safePath.EndsWith('/')) safePath += "/";
        return new UriBuilder(Uri.UriSchemeHttp, safeHost, port, safePath).Uri.AbsoluteUri;
    }

    public static async Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        HttpClient http,
        OAuthProviderEndpoints endpoints,
        string clientId,
        string? clientSecret,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "OAuth Client ID is required.");
        }

        if (endpoints.RequiresClientSecret && string.IsNullOrWhiteSpace(clientSecret))
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "OAuth Client Secret is required for this connector.");
        }

        var port = AllocateFreeLoopbackPort();
        var redirectUri = BuildLoopbackRedirectUri(port, endpoints.RedirectHost, endpoints.RedirectPath);
        var (verifier, challenge) = GeneratePkcePair();
        var state = GenerateState();

        var query = new StringBuilder();
        query.Append($"client_id={Uri.EscapeDataString(clientId.Trim())}");
        query.Append($"&redirect_uri={Uri.EscapeDataString(redirectUri)}");
        query.Append("&response_type=code");
        query.Append($"&scope={Uri.EscapeDataString(endpoints.Scopes)}");
        query.Append($"&code_challenge={Uri.EscapeDataString(challenge)}");
        query.Append("&code_challenge_method=S256");
        query.Append($"&state={Uri.EscapeDataString(state)}");
        if (!string.IsNullOrWhiteSpace(endpoints.ExtraAuthQuery))
        {
            query.Append('&').Append(endpoints.ExtraAuthQuery.TrimStart('&'));
        }

        var authUrl = $"{endpoints.AuthorizationEndpoint}?{query}";

        using var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add(redirectUri);
            listener.Start();
        }
        catch (Exception ex)
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, $"Failed to start local OAuth callback listener ({redirectUri}): {ex.Message}");
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            listener.Stop();
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, $"Failed to open browser for OAuth login: {ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        HttpListenerContext ctx;
        try
        {
            // Lewati request sampingan browser seperti /favicon.ico agar callback OAuth di root "/" tetap tertangkap bersih
            while (true)
            {
                var incoming = await listener.GetContextAsync().WaitAsync(timeoutCts.Token);
                var reqPath = incoming.Request.Url?.AbsolutePath ?? string.Empty;
                var hasOAuthParams = !string.IsNullOrEmpty(incoming.Request.QueryString["code"])
                                     || !string.IsNullOrEmpty(incoming.Request.QueryString["error"])
                                     || !string.IsNullOrEmpty(incoming.Request.QueryString["state"]);

                if (!hasOAuthParams && reqPath.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        incoming.Response.StatusCode = 204;
                        incoming.Response.OutputStream.Close();
                    }
                    catch { }
                    continue;
                }

                ctx = incoming;
                break;
            }
        }
        catch (OperationCanceledException)
        {
            try { listener.Stop(); } catch { }
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "OAuth login timed out or was cancelled.");
        }

        var code = ctx.Request.QueryString["code"];
        var returnedState = ctx.Request.QueryString["state"];
        var error = ctx.Request.QueryString["error"];

        var okHtml = string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(code) && string.Equals(returnedState, state, StringComparison.Ordinal)
            ? "<html><body style='font-family:sans-serif;background:#0e0e10;color:#f3f4f6;padding:32px;'><h2>KryonDesk Connected</h2><p>Authorization complete. You may close this browser tab.</p></body></html>"
            : $"<html><body style='font-family:sans-serif;background:#0e0e10;color:#f87171;padding:32px;'><h2>Authorization Failed</h2><p>{WebUtility.HtmlEncode(error ?? "Invalid state or missing code.")}</p></body></html>";

        try
        {
            var buf = Encoding.UTF8.GetBytes(okHtml);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            await ctx.Response.OutputStream.WriteAsync(buf, CancellationToken.None);
            ctx.Response.OutputStream.Close();
        }
        catch { }
        finally
        {
            listener.Stop();
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, $"OAuth provider returned error: {error}");
        }

        if (string.IsNullOrWhiteSpace(code) || !string.Equals(returnedState, state, StringComparison.Ordinal))
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "OAuth callback validation failed (state mismatch or missing code).");
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId.Trim(),
            ["code_verifier"] = verifier
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            form["client_secret"] = clientSecret.Trim();
        }

        return await ExchangeTokenAsync(http, endpoints.TokenEndpoint, form, cancellationToken);
    }

    public static async Task<OAuthTokenResult> RefreshAccessTokenAsync(
        HttpClient http,
        string tokenEndpoint,
        string clientId,
        string? clientSecret,
        string refreshToken,
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "Missing OAuth client_id or refresh_token.");
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken.Trim(),
            ["client_id"] = clientId.Trim()
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            form["client_secret"] = clientSecret.Trim();
        }
        if (!string.IsNullOrWhiteSpace(scope))
        {
            form["scope"] = scope;
        }

        return await ExchangeTokenAsync(http, tokenEndpoint, form, cancellationToken);
    }

    // Mengambil access token valid dari ConnectorConfig (mendukung manual access_token, atau refresh otomatis via refresh_token)
    public static async Task<(bool Ok, string AccessToken, bool Refreshed, string Error)> EnsureValidAccessTokenAsync(
        HttpClient http,
        ConnectorConfig config,
        string tokenEndpoint,
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        var accessToken = GetDecryptedSecret(config, "access_token");
        var fallbackToken = GetDecryptedSecret(config, "token");
        var effectiveToken = !string.IsNullOrWhiteSpace(accessToken) ? accessToken : fallbackToken;

        var expiresRaw = config.Settings.TryGetValue("token_expires_utc", out var exp) ? exp : string.Empty;
        var hasExpiry = DateTimeOffset.TryParse(expiresRaw, out var expiresAt);
        var isExpired = hasExpiry && expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2);

        if (!string.IsNullOrWhiteSpace(effectiveToken) && !isExpired)
        {
            return (true, effectiveToken, false, string.Empty);
        }

        var refreshToken = GetDecryptedSecret(config, "refresh_token");
        var clientId = GetDecryptedSecret(config, "client_id");
        if (string.IsNullOrWhiteSpace(clientId) && config.Settings.TryGetValue("client_id", out var plainCid))
        {
            clientId = plainCid;
        }
        var clientSecret = GetDecryptedSecret(config, "client_secret");

        if (string.IsNullOrWhiteSpace(refreshToken) || string.IsNullOrWhiteSpace(clientId))
        {
            if (!string.IsNullOrWhiteSpace(effectiveToken))
            {
                return (true, effectiveToken, false, string.Empty);
            }
            return (false, string.Empty, false, "Connector is not signed in. Connect via OAuth2 PKCE or provide an access token.");
        }

        var refreshed = await RefreshAccessTokenAsync(http, tokenEndpoint, clientId, clientSecret, refreshToken, scope, cancellationToken);
        if (!refreshed.Success)
        {
            return (false, string.Empty, false, refreshed.ErrorMessage);
        }

        SaveTokensToConfig(config, refreshed);
        return (true, refreshed.AccessToken, true, string.Empty);
    }

    public static void SaveTokensToConfig(ConnectorConfig config, OAuthTokenResult tokenResult)
    {
        if (!string.IsNullOrWhiteSpace(tokenResult.AccessToken))
        {
            config.EncryptedSecrets["access_token"] = DpapiSecretStore.Encrypt(tokenResult.AccessToken);
        }
        if (!string.IsNullOrWhiteSpace(tokenResult.RefreshToken))
        {
            config.EncryptedSecrets["refresh_token"] = DpapiSecretStore.Encrypt(tokenResult.RefreshToken);
        }
        if (tokenResult.ExpiresAtUtc > DateTimeOffset.MinValue)
        {
            config.Settings["token_expires_utc"] = tokenResult.ExpiresAtUtc.ToString("O");
        }
    }

    public static string GetDecryptedSecret(ConnectorConfig config, string key)
        => config.EncryptedSecrets.TryGetValue(key, out var enc) && !string.IsNullOrWhiteSpace(enc)
            ? DpapiSecretStore.Decrypt(enc)
            : string.Empty;

    private static async Task<OAuthTokenResult> ExchangeTokenAsync(
        HttpClient http,
        string tokenEndpoint,
        Dictionary<string, string> form,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form)
            };
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, $"OAuth token exchange failed ({(int)resp.StatusCode}): {Truncate(body, 260)}");
            }

            var node = JsonNode.Parse(body);
            var access = node?["access_token"]?.GetValue<string>() ?? string.Empty;
            var refresh = node?["refresh_token"]?.GetValue<string>() ?? string.Empty;
            var expiresIn = node?["expires_in"]?.GetValue<int>() ?? 3600;

            if (string.IsNullOrWhiteSpace(access))
            {
                return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, "OAuth token response did not include access_token.");
            }

            return new OAuthTokenResult(
                true,
                access,
                refresh,
                DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)),
                string.Empty);
        }
        catch (Exception ex)
        {
            return new OAuthTokenResult(false, "", "", DateTimeOffset.MinValue, $"OAuth token exchange error: {ex.Message}");
        }
    }

    public static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "...";
}
