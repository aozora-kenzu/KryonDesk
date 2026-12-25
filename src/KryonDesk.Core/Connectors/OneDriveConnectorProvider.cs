using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Connectors;

// Built-in native Connector untuk Microsoft OneDrive via Microsoft Graph API + OAuth2 PKCE (public client)
public sealed class OneDriveConnectorProvider : IConnectorProvider
{
    public const string AuthEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";
    public const string TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
    public const string Scope = "offline_access User.Read Files.ReadWrite";
    private const string GraphBase = "https://graph.microsoft.com/v1.0";

    private readonly HttpClient _http;

    public OneDriveConnectorProvider(HttpClient http) => _http = http;

    public ConnectorKind Kind => ConnectorKind.OneDrive;
    public string DefaultId => "onedrive";
    public string Name => "OneDrive";
    public string Handle => "@OneDrive";
    public string Description => "Browse, search, read, upload, and delete files in Microsoft OneDrive via Graph API.";
    public string MarketplaceGroup => "Cloud Storage";
    public string IconName => "connector-onedrive";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.OAuthPkce;

    public static OAuthProviderEndpoints CreateEndpoints() => new(
        AuthEndpoint,
        TokenEndpoint,
        Scope,
        RequiresClientSecret: false,
        RedirectHost: "localhost",
        RedirectPath: "/");

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        new()
        {
            Name = "list_items",
            Title = "List folder items",
            Description = "List files and folders in OneDrive root or a relative path (e.g. 'Documents/Projects').",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\",\"description\":\"Optional relative folder path (empty = root)\"}}}"
        },
        new()
        {
            Name = "search_items",
            Title = "Search OneDrive files",
            Description = "Search for files and folders across OneDrive by query string.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"]}"
        },
        new()
        {
            Name = "read_text_file",
            Title = "Read text file",
            Description = "Download and read UTF-8 text content of a OneDrive file by relative path.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}"
        },
        new()
        {
            Name = "upload_text_file",
            Title = "Upload or overwrite text file",
            Description = "Upload a UTF-8 text file to a relative path in OneDrive.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}"
        },
        new()
        {
            Name = "delete_item",
            Title = "Delete file or folder",
            Description = "Delete a OneDrive file or folder by relative path.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}"
        }
    ];

    public async Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, TokenEndpoint, Scope, cancellationToken);
        if (!okTok) return new ConnectorTestResult(false, string.Empty, err);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{GraphBase}/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req, cancellationToken);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken);

        if (!resp.IsSuccessStatusCode)
        {
            return new ConnectorTestResult(false, string.Empty, $"OneDrive auth check failed ({(int)resp.StatusCode}): {Truncate(body, 220)}");
        }

        try
        {
            var node = JsonNode.Parse(body);
            var upn = node?["userPrincipalName"]?.GetValue<string>() ?? node?["mail"]?.GetValue<string>() ?? "Microsoft Account";
            return new ConnectorTestResult(true, upn, $"Connected to OneDrive as {upn}");
        }
        catch
        {
            return new ConnectorTestResult(true, "OneDrive", "Connected to OneDrive.");
        }
    }

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, TokenEndpoint, Scope, cancellationToken);
        if (!okTok) return new ConnectorExecutionResult(true, err);

        try
        {
            return actionName.Trim().ToLowerInvariant() switch
            {
                "list_items" => await ListItemsAsync(token, arguments, cancellationToken),
                "search_items" => await SearchItemsAsync(token, arguments, cancellationToken),
                "read_text_file" => await ReadTextFileAsync(token, arguments, cancellationToken),
                "upload_text_file" => await UploadTextFileAsync(token, arguments, cancellationToken),
                "delete_item" => await DeleteItemAsync(token, arguments, cancellationToken),
                _ => new ConnectorExecutionResult(true, $"Unknown OneDrive action: '{actionName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"OneDrive action '{actionName}' failed: {ex.Message}");
        }
    }

    private async Task<ConnectorExecutionResult> ListItemsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var path = (args["path"]?.GetValue<string>() ?? "").Trim().Trim('/');
        var url = string.IsNullOrWhiteSpace(path)
            ? $"{GraphBase}/me/drive/root/children?$top=50"
            : $"{GraphBase}/me/drive/root:/{EncodePath(path)}:/children?$top=50";

        using var req = CreateRequest(HttpMethod.Get, url, token);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) return new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 1200)}");

        return FormatItemList(body);
    }

    private async Task<ConnectorExecutionResult> SearchItemsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var query = args["query"]?.GetValue<string>()?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(query)) return new ConnectorExecutionResult(true, "Missing required parameter 'query'.");

        var escaped = Uri.EscapeDataString(query.Replace("'", "''"));
        using var req = CreateRequest(HttpMethod.Get, $"{GraphBase}/me/drive/root/search(q='{escaped}')?$top=30", token);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) return new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 1200)}");

        return FormatItemList(body);
    }

    private async Task<ConnectorExecutionResult> ReadTextFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var path = (args["path"]?.GetValue<string>() ?? "").Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(path)) return new ConnectorExecutionResult(true, "Missing required parameter 'path'.");

        using var req = CreateRequest(HttpMethod.Get, $"{GraphBase}/me/drive/root:/{EncodePath(path)}:/content", token);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? new ConnectorExecutionResult(false, Truncate(body, 24000))
            : new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 1200)}");
    }

    private async Task<ConnectorExecutionResult> UploadTextFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var path = (args["path"]?.GetValue<string>() ?? "").Trim().Trim('/');
        var content = args["content"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(path)) return new ConnectorExecutionResult(true, "Missing required parameter 'path'.");

        using var req = CreateRequest(HttpMethod.Put, $"{GraphBase}/me/drive/root:/{EncodePath(path)}:/content", token);
        req.Content = new StringContent(content, Encoding.UTF8, "text/plain");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? new ConnectorExecutionResult(false, $"Uploaded '{path}' to OneDrive.")
            : new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 1200)}");
    }

    private async Task<ConnectorExecutionResult> DeleteItemAsync(string token, JsonObject args, CancellationToken ct)
    {
        var path = (args["path"]?.GetValue<string>() ?? "").Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(path)) return new ConnectorExecutionResult(true, "Missing required parameter 'path'.");

        using var req = CreateRequest(HttpMethod.Delete, $"{GraphBase}/me/drive/root:/{EncodePath(path)}", token);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? new ConnectorExecutionResult(false, $"Deleted '{path}' from OneDrive.")
            : new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 1200)}");
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.UserAgent.ParseAdd($"KryonDesk/{GitHubUpdateService.CurrentVersion}");
        return req;
    }

    private static ConnectorExecutionResult FormatItemList(string body)
    {
        var arr = JsonNode.Parse(body)?["value"] as JsonArray;
        if (arr is null || arr.Count == 0) return new ConnectorExecutionResult(false, "No OneDrive items found.");

        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            var kind = item?["folder"] is not null ? "folder" : "file";
            var name = item?["name"]?.GetValue<string>() ?? "";
            var size = item?["size"]?.GetValue<long>() ?? 0;
            sb.AppendLine($"[{kind}] {name} ({size} bytes)");
        }
        return new ConnectorExecutionResult(false, sb.ToString().TrimEnd());
    }

    private static string EncodePath(string path)
        => ConnectorPathValidator.ValidateAndEncodePath(path, "path", allowEmpty: false, disallowColon: true);

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "\n...[truncated]";
}
