using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Connectors;

// Utilitas bersama Google Workspace OAuth2 PKCE (BYO Client ID/Secret terenkripsi DPAPI)
public static partial class GoogleOAuthSupport
{
    public const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,63}/[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex StrictMimeTypeRegex();

    public static bool HasHeaderControlChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch == '\r' || ch == '\n' || ch < 0x20 || ch == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    public static string ValidateHeaderSafe(string? rawValue, string fieldName)
    {
        if (rawValue is null)
        {
            return string.Empty;
        }

        if (HasHeaderControlChars(rawValue))
        {
            throw new ArgumentException($"Invalid control character (CR/LF/control) in '{fieldName}'.");
        }

        return rawValue.Trim();
    }

    public static string EncodeRfc2047IfNeeded(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var hasNonAscii = false;
        foreach (var ch in value)
        {
            if (ch > 0x7E)
            {
                hasNonAscii = true;
                break;
            }
        }

        if (!hasNonAscii)
        {
            return value;
        }

        return $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
    }

    public static bool IsValidMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType) || HasHeaderControlChars(mimeType))
        {
            return false;
        }

        return StrictMimeTypeRegex().IsMatch(mimeType.Trim());
    }

    public static string? GetRawString(JsonObject args, string key)
        => args[key]?.GetValue<string>();

    public static bool IsGoogleWorkspaceConnector(ConnectorKind kind) => kind is
        ConnectorKind.Gmail or
        ConnectorKind.GoogleDrive or
        ConnectorKind.GoogleDocs or
        ConnectorKind.GoogleSheets;

    public static OAuthProviderEndpoints CreateEndpoints(string scope) => new(
        AuthEndpoint,
        TokenEndpoint,
        $"openid email {scope}",
        RequiresClientSecret: false,
        ExtraAuthQuery: "access_type=offline&prompt=consent",
        RedirectHost: "127.0.0.1",
        RedirectPath: "/");

    public static async Task<(bool Ok, string Body, int StatusCode)> SendJsonAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string accessToken,
        JsonNode? payload,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd($"KryonDesk/{GitHubUpdateService.CurrentVersion}");
        if (payload is not null)
        {
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return (resp.IsSuccessStatusCode, text, (int)resp.StatusCode);
    }

    public static async Task<ConnectorTestResult> VerifyUserInfoAsync(
        HttpClient http,
        ConnectorConfig config,
        string serviceName,
        CancellationToken ct)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(http, config, TokenEndpoint, null, ct);
        if (!okTok)
        {
            return new ConnectorTestResult(false, string.Empty, err);
        }

        var (ok, body, status) = await SendJsonAsync(http, HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo", token, null, ct);
        if (!ok)
        {
            return new ConnectorTestResult(false, string.Empty, $"{serviceName} token check failed ({status}): {Truncate(body, 200)}");
        }

        try
        {
            var node = JsonNode.Parse(body);
            var email = node?["email"]?.GetValue<string>() ?? "Google Account";
            return new ConnectorTestResult(true, email, $"Connected to {serviceName} as {email}");
        }
        catch
        {
            return new ConnectorTestResult(true, "Google Account", $"Connected to {serviceName}.");
        }
    }

    public static string RequireString(JsonObject args, string key)
    {
        var value = GetString(args, key, "");
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"Missing required parameter '{key}'.");
        return value;
    }

    public static string GetString(JsonObject args, string key, string fallback)
        => args[key]?.GetValue<string>()?.Trim() is { Length: > 0 } val ? val : fallback;

    public static int GetInt(JsonObject args, string key, int fallback)
    {
        try
        {
            var node = args[key];
            if (node is null) return fallback;
            if (node.GetValueKind() == JsonValueKind.Number) return node.GetValue<int>();
            return int.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
        }
        catch { return fallback; }
    }

    public static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "\n...[truncated]";
}

// 1. Gmail Connector
public sealed class GmailConnectorProvider : IConnectorProvider
{
    public const string Scope = "https://www.googleapis.com/auth/gmail.modify";
    private const string ApiBase = "https://gmail.googleapis.com/gmail/v1/users/me";
    private readonly HttpClient _http;

    public GmailConnectorProvider(HttpClient http) => _http = http;

    public ConnectorKind Kind => ConnectorKind.Gmail;
    public string DefaultId => "gmail";
    public string Name => "Gmail";
    public string Handle => "@Gmail";
    public string Description => "Search, read, draft, label, and send emails in Gmail with granular per-action permissions.";
    public string MarketplaceGroup => "Google Workspace";
    public string IconName => "connector-gmail";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.OAuthPkce;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        new()
        {
            Name = "search_messages",
            Title = "Search emails",
            Description = "Search Gmail messages using standard Gmail query syntax (e.g. 'from:boss is:unread').",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"max_results\":{\"type\":\"integer\"}}}"
        },
        new()
        {
            Name = "get_message",
            Title = "Read email message",
            Description = "Read subject, sender, date, and decoded plain text body of a Gmail message by ID.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"message_id\":{\"type\":\"string\"}},\"required\":[\"message_id\"]}"
        },
        new()
        {
            Name = "list_labels",
            Title = "List Gmail labels",
            Description = "List available labels in the connected Gmail mailbox.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
        },
        new()
        {
            Name = "create_draft",
            Title = "Create email draft",
            Description = "Create a Gmail draft without sending it.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"to\":{\"type\":\"string\"},\"cc\":{\"type\":\"string\"},\"bcc\":{\"type\":\"string\"},\"subject\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"}},\"required\":[\"to\",\"subject\",\"body\"]}"
        },
        new()
        {
            Name = "send_email",
            Title = "Send email",
            Description = "Send an email immediately from the connected Gmail account.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"to\":{\"type\":\"string\"},\"cc\":{\"type\":\"string\"},\"bcc\":{\"type\":\"string\"},\"subject\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"}},\"required\":[\"to\",\"subject\",\"body\"]}"
        },
        new()
        {
            Name = "trash_message",
            Title = "Move email to Trash",
            Description = "Move a Gmail message to Trash by ID.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"message_id\":{\"type\":\"string\"}},\"required\":[\"message_id\"]}"
        }
    ];

    public Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
        => GoogleOAuthSupport.VerifyUserInfoAsync(_http, config, "Gmail", cancellationToken);

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, GoogleOAuthSupport.TokenEndpoint, null, cancellationToken);
        if (!okTok) return new ConnectorExecutionResult(true, err);

        try
        {
            return actionName.Trim().ToLowerInvariant() switch
            {
                "search_messages" => await SearchMessagesAsync(token, arguments, cancellationToken),
                "get_message" => await GetMessageAsync(token, arguments, cancellationToken),
                "list_labels" => await ListLabelsAsync(token, cancellationToken),
                "create_draft" => await CreateOrSendAsync(token, arguments, sendImmediately: false, cancellationToken),
                "send_email" => await CreateOrSendAsync(token, arguments, sendImmediately: true, cancellationToken),
                "trash_message" => await TrashMessageAsync(token, arguments, cancellationToken),
                _ => new ConnectorExecutionResult(true, $"Unknown Gmail action: '{actionName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"Gmail action '{actionName}' failed: {ex.Message}");
        }
    }

    private async Task<ConnectorExecutionResult> SearchMessagesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var q = GoogleOAuthSupport.GetString(args, "query", "");
        var max = Math.Clamp(GoogleOAuthSupport.GetInt(args, "max_results", 10), 1, 30);
        var url = $"{ApiBase}/messages?maxResults={max}" + (string.IsNullOrWhiteSpace(q) ? "" : $"&q={Uri.EscapeDataString(q)}");

        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, url, token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");

        var messages = JsonNode.Parse(body)?["messages"] as JsonArray;
        if (messages is null || messages.Count == 0) return new ConnectorExecutionResult(false, "No Gmail messages matched.");

        var sb = new StringBuilder();
        foreach (var item in messages.Take(10))
        {
            var id = item?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;

            var (mOk, mBody, _) = await GoogleOAuthSupport.SendJsonAsync(
                _http,
                HttpMethod.Get,
                $"{ApiBase}/messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=Subject&metadataHeaders=From&metadataHeaders=Date",
                token,
                null,
                ct);

            if (!mOk)
            {
                sb.AppendLine($"- ID: {id}");
                continue;
            }

            var mNode = JsonNode.Parse(mBody);
            var headers = mNode?["payload"]?["headers"] as JsonArray;
            var subject = FindHeader(headers, "Subject");
            var from = FindHeader(headers, "From");
            var date = FindHeader(headers, "Date");
            var snippet = mNode?["snippet"]?.GetValue<string>() ?? "";
            sb.AppendLine($"- [{id}] {subject} | From: {from} | {date}\n  {snippet}");
        }

        return new ConnectorExecutionResult(false, sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> GetMessageAsync(string token, JsonObject args, CancellationToken ct)
    {
        var id = GoogleOAuthSupport.RequireString(args, "message_id");
        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, $"{ApiBase}/messages/{Uri.EscapeDataString(id)}?format=full", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");

        var node = JsonNode.Parse(body);
        var headers = node?["payload"]?["headers"] as JsonArray;
        var sb = new StringBuilder();
        sb.AppendLine($"Subject: {FindHeader(headers, "Subject")}");
        sb.AppendLine($"From: {FindHeader(headers, "From")}");
        sb.AppendLine($"To: {FindHeader(headers, "To")}");
        sb.AppendLine($"Date: {FindHeader(headers, "Date")}");
        sb.AppendLine("---");
        var decoded = ExtractBodyText(node?["payload"]);
        sb.Append(string.IsNullOrWhiteSpace(decoded) ? (node?["snippet"]?.GetValue<string>() ?? "") : GoogleOAuthSupport.Truncate(decoded, 16000));
        return new ConnectorExecutionResult(false, sb.ToString());
    }

    private async Task<ConnectorExecutionResult> ListLabelsAsync(string token, CancellationToken ct)
    {
        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, $"{ApiBase}/labels", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
        var labels = JsonNode.Parse(body)?["labels"] as JsonArray;
        if (labels is null) return new ConnectorExecutionResult(false, GoogleOAuthSupport.Truncate(body, 8000));
        return new ConnectorExecutionResult(false, string.Join("\n", labels.Select(l => $"- {l?["name"]} (id: {l?["id"]})")));
    }

    internal static string BuildRfc2822Message(
        string to,
        string subject,
        string textBody,
        string? cc = null,
        string? bcc = null)
    {
        var safeTo = GoogleOAuthSupport.ValidateHeaderSafe(to, "to");
        if (string.IsNullOrWhiteSpace(safeTo))
        {
            throw new ArgumentException("Missing required parameter 'to'.");
        }

        var safeSubject = GoogleOAuthSupport.ValidateHeaderSafe(subject, "subject");
        if (string.IsNullOrWhiteSpace(safeSubject))
        {
            throw new ArgumentException("Missing required parameter 'subject'.");
        }

        var safeCc = GoogleOAuthSupport.ValidateHeaderSafe(cc, "cc");
        var safeBcc = GoogleOAuthSupport.ValidateHeaderSafe(bcc, "bcc");

        // Encode subject non-ASCII sesuai RFC 2047 UTF-8 Base64 agar header tetap valid secara RFC 2822
        var encodedSubject = GoogleOAuthSupport.EncodeRfc2047IfNeeded(safeSubject);

        var sb = new StringBuilder();
        sb.Append("To: ").Append(safeTo).Append("\r\n");
        if (!string.IsNullOrWhiteSpace(safeCc))
        {
            sb.Append("Cc: ").Append(safeCc).Append("\r\n");
        }
        if (!string.IsNullOrWhiteSpace(safeBcc))
        {
            sb.Append("Bcc: ").Append(safeBcc).Append("\r\n");
        }
        sb.Append("Subject: ").Append(encodedSubject).Append("\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        sb.Append("Content-Type: text/plain; charset=\"UTF-8\"\r\n\r\n");
        sb.Append(textBody ?? string.Empty);
        return sb.ToString();
    }

    private async Task<ConnectorExecutionResult> CreateOrSendAsync(string token, JsonObject args, bool sendImmediately, CancellationToken ct)
    {
        // Validasi string mentah sebelum Trim agar CR/LF/karakter kontrol di tepi header tidak terlewat
        var rawTo = GoogleOAuthSupport.GetRawString(args, "to") ?? string.Empty;
        var rawCc = GoogleOAuthSupport.GetRawString(args, "cc");
        var rawBcc = GoogleOAuthSupport.GetRawString(args, "bcc");
        var rawSubject = GoogleOAuthSupport.GetRawString(args, "subject") ?? string.Empty;
        var textBody = GoogleOAuthSupport.GetRawString(args, "body") ?? string.Empty;

        var mime = BuildRfc2822Message(rawTo, rawSubject, textBody, rawCc, rawBcc);
        var to = rawTo.Trim();
        var raw = OAuthPkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(mime));

        var url = sendImmediately ? $"{ApiBase}/messages/send" : $"{ApiBase}/drafts";
        JsonObject payload = sendImmediately
            ? new JsonObject { ["raw"] = raw }
            : new JsonObject { ["message"] = new JsonObject { ["raw"] = raw } };

        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, url, token, payload, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
        var id = JsonNode.Parse(body)?["id"]?.GetValue<string>() ?? "";
        return new ConnectorExecutionResult(false, sendImmediately ? $"Email sent to {to} (id: {id})." : $"Draft created for {to} (draft_id: {id}).");
    }

    private async Task<ConnectorExecutionResult> TrashMessageAsync(string token, JsonObject args, CancellationToken ct)
    {
        var id = GoogleOAuthSupport.RequireString(args, "message_id");
        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, $"{ApiBase}/messages/{Uri.EscapeDataString(id)}/trash", token, null, ct);
        return ok
            ? new ConnectorExecutionResult(false, $"Message '{id}' moved to Trash.")
            : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
    }

    private static string FindHeader(JsonArray? headers, string name)
    {
        if (headers is null) return string.Empty;
        foreach (var h in headers)
        {
            if (string.Equals(h?["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase))
            {
                return h?["value"]?.GetValue<string>() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static string ExtractBodyText(JsonNode? payload)
    {
        if (payload is null) return string.Empty;
        var data = payload["body"]?["data"]?.GetValue<string>();
        var mime = payload["mimeType"]?.GetValue<string>() ?? "";
        if (!string.IsNullOrWhiteSpace(data) && mime.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            return DecodeBase64Url(data);
        }

        if (payload["parts"] is JsonArray parts)
        {
            foreach (var p in parts)
            {
                var found = ExtractBodyText(p);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }

        return !string.IsNullOrWhiteSpace(data) ? DecodeBase64Url(data) : string.Empty;
    }

    private static string DecodeBase64Url(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        var mod = s.Length % 4;
        if (mod > 0) s += new string('=', 4 - mod);
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return string.Empty; }
    }
}

// 2. Google Drive Connector
public sealed class GoogleDriveConnectorProvider : IConnectorProvider
{
    public const string Scope = "https://www.googleapis.com/auth/drive";
    private const string ApiBase = "https://www.googleapis.com/drive/v3";
    private readonly HttpClient _http;

    public GoogleDriveConnectorProvider(HttpClient http) => _http = http;

    public ConnectorKind Kind => ConnectorKind.GoogleDrive;
    public string DefaultId => "google-drive";
    public string Name => "Google Drive";
    public string Handle => "@GoogleDrive";
    public string Description => "Search, list, read/export text documents, create folders, upload text files, and delete files in Google Drive.";
    public string MarketplaceGroup => "Google Workspace";
    public string IconName => "connector-google-drive";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.OAuthPkce;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        new()
        {
            Name = "list_files",
            Title = "Search or list files",
            Description = "List or search files in Google Drive (optional Drive API query q).",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\",\"description\":\"Optional Drive search query, e.g. name contains 'notes'\"},\"page_size\":{\"type\":\"integer\"}}}"
        },
        new()
        {
            Name = "read_file_text",
            Title = "Read or export file text",
            Description = "Read a plain text/Markdown file or export a Google Doc/Sheet to plain text/CSV.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"file_id\":{\"type\":\"string\"},\"export_mime\":{\"type\":\"string\",\"description\":\"Optional export MIME (default text/plain)\"}},\"required\":[\"file_id\"]}"
        },
        new()
        {
            Name = "create_folder",
            Title = "Create folder",
            Description = "Create a new folder in Google Drive.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"parent_id\":{\"type\":\"string\"}},\"required\":[\"name\"]}"
        },
        new()
        {
            Name = "upload_text_file",
            Title = "Upload text file",
            Description = "Create a new text/Markdown/JSON file in Google Drive.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"mime_type\":{\"type\":\"string\"},\"parent_id\":{\"type\":\"string\"}},\"required\":[\"name\",\"content\"]}"
        },
        new()
        {
            Name = "delete_file",
            Title = "Delete file",
            Description = "Permanently delete a file from Google Drive by file_id.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"file_id\":{\"type\":\"string\"}},\"required\":[\"file_id\"]}"
        }
    ];

    public Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
        => GoogleOAuthSupport.VerifyUserInfoAsync(_http, config, "Google Drive", cancellationToken);

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, GoogleOAuthSupport.TokenEndpoint, null, cancellationToken);
        if (!okTok) return new ConnectorExecutionResult(true, err);

        try
        {
            return actionName.Trim().ToLowerInvariant() switch
            {
                "list_files" => await ListFilesAsync(token, arguments, cancellationToken),
                "read_file_text" => await ReadFileTextAsync(token, arguments, cancellationToken),
                "create_folder" => await CreateFolderAsync(token, arguments, cancellationToken),
                "upload_text_file" => await UploadTextFileAsync(token, arguments, cancellationToken),
                "delete_file" => await DeleteFileAsync(token, arguments, cancellationToken),
                _ => new ConnectorExecutionResult(true, $"Unknown Google Drive action: '{actionName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"Google Drive action '{actionName}' failed: {ex.Message}");
        }
    }

    private async Task<ConnectorExecutionResult> ListFilesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var q = GoogleOAuthSupport.GetString(args, "query", "trashed = false");
        var size = Math.Clamp(GoogleOAuthSupport.GetInt(args, "page_size", 20), 1, 100);
        var url = $"{ApiBase}/files?pageSize={size}&fields=files(id,name,mimeType,modifiedTime,size)&q={Uri.EscapeDataString(q)}";
        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, url, token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");

        var files = JsonNode.Parse(body)?["files"] as JsonArray;
        if (files is null || files.Count == 0) return new ConnectorExecutionResult(false, "No Drive files found.");

        var sb = new StringBuilder();
        foreach (var f in files)
        {
            sb.AppendLine($"- {f?["name"]} (id: {f?["id"]}, type: {f?["mimeType"]}, modified: {f?["modifiedTime"]})");
        }
        return new ConnectorExecutionResult(false, sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ReadFileTextAsync(string token, JsonObject args, CancellationToken ct)
    {
        var fileId = GoogleOAuthSupport.RequireString(args, "file_id");
        var exportMime = GoogleOAuthSupport.GetString(args, "export_mime", "");

        var (metaOk, metaBody, metaStatus) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, $"{ApiBase}/files/{Uri.EscapeDataString(fileId)}?fields=id,name,mimeType", token, null, ct);
        if (!metaOk) return new ConnectorExecutionResult(true, $"HTTP {metaStatus}: {GoogleOAuthSupport.Truncate(metaBody, 1200)}");

        var mime = JsonNode.Parse(metaBody)?["mimeType"]?.GetValue<string>() ?? "";
        string downloadUrl;
        if (mime.StartsWith("application/vnd.google-apps.", StringComparison.OrdinalIgnoreCase))
        {
            var targetMime = !string.IsNullOrWhiteSpace(exportMime)
                ? exportMime
                : mime.Contains("spreadsheet", StringComparison.OrdinalIgnoreCase) ? "text/csv" : "text/plain";
            downloadUrl = $"{ApiBase}/files/{Uri.EscapeDataString(fileId)}/export?mimeType={Uri.EscapeDataString(targetMime)}";
        }
        else
        {
            downloadUrl = $"{ApiBase}/files/{Uri.EscapeDataString(fileId)}?alt=media";
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? new ConnectorExecutionResult(false, GoogleOAuthSupport.Truncate(content, 24000))
            : new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {GoogleOAuthSupport.Truncate(content, 1200)}");
    }

    private async Task<ConnectorExecutionResult> CreateFolderAsync(string token, JsonObject args, CancellationToken ct)
    {
        var rawName = GoogleOAuthSupport.GetRawString(args, "name") ?? string.Empty;
        var name = GoogleOAuthSupport.ValidateHeaderSafe(rawName, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Missing required parameter 'name'.");
        }

        var payload = new JsonObject
        {
            ["name"] = name,
            ["mimeType"] = "application/vnd.google-apps.folder"
        };
        var rawParentId = GoogleOAuthSupport.GetRawString(args, "parent_id");
        var parentId = GoogleOAuthSupport.ValidateHeaderSafe(rawParentId, "parent_id");
        if (!string.IsNullOrWhiteSpace(parentId)) payload["parents"] = new JsonArray(parentId);

        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, $"{ApiBase}/files", token, payload, ct);
        return ok
            ? new ConnectorExecutionResult(false, $"Folder created: {GoogleOAuthSupport.Truncate(body, 600)}")
            : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
    }

    private async Task<ConnectorExecutionResult> UploadTextFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var rawName = GoogleOAuthSupport.GetRawString(args, "name") ?? string.Empty;
        var name = GoogleOAuthSupport.ValidateHeaderSafe(rawName, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Missing required parameter 'name'.");
        }

        var content = GoogleOAuthSupport.GetRawString(args, "content") ?? string.Empty;
        var rawMime = GoogleOAuthSupport.GetRawString(args, "mime_type");
        var mime = string.IsNullOrEmpty(rawMime)
            ? "text/plain"
            : GoogleOAuthSupport.ValidateHeaderSafe(rawMime, "mime_type");

        if (string.IsNullOrWhiteSpace(mime))
        {
            mime = "text/plain";
        }

        // Validasi ketat mime_type untuk mencegah MIME header injection pada body multipart
        if (!GoogleOAuthSupport.IsValidMimeType(mime))
        {
            throw new ArgumentException($"Invalid MIME type '{mime}'. Expected format 'type/subtype' without control characters.");
        }

        var rawParentId = GoogleOAuthSupport.GetRawString(args, "parent_id");
        var parentId = GoogleOAuthSupport.ValidateHeaderSafe(rawParentId, "parent_id");

        var meta = new JsonObject { ["name"] = name, ["mimeType"] = mime };
        if (!string.IsNullOrWhiteSpace(parentId)) meta["parents"] = new JsonArray(parentId);

        var boundary = "kryon_" + Guid.NewGuid().ToString("N");
        var multipart = $"--{boundary}\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n{meta.ToJsonString()}\r\n--{boundary}\r\nContent-Type: {mime}; charset=UTF-8\r\n\r\n{content}\r\n--{boundary}--";

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(multipart, Encoding.UTF8);
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode
            ? new ConnectorExecutionResult(false, $"Uploaded '{name}': {GoogleOAuthSupport.Truncate(body, 600)}")
            : new ConnectorExecutionResult(true, $"HTTP {(int)resp.StatusCode}: {GoogleOAuthSupport.Truncate(body, 1200)}");
    }

    private async Task<ConnectorExecutionResult> DeleteFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var fileId = GoogleOAuthSupport.RequireString(args, "file_id");
        var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Delete, $"{ApiBase}/files/{Uri.EscapeDataString(fileId)}", token, null, ct);
        return ok
            ? new ConnectorExecutionResult(false, $"File '{fileId}' deleted from Google Drive.")
            : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
    }
}

// 3. Google Docs Connector
public sealed class GoogleDocsConnectorProvider : IConnectorProvider
{
    public const string Scope = "https://www.googleapis.com/auth/documents";
    private const string ApiBase = "https://docs.googleapis.com/v1/documents";
    private readonly HttpClient _http;

    public GoogleDocsConnectorProvider(HttpClient http) => _http = http;

    public ConnectorKind Kind => ConnectorKind.GoogleDocs;
    public string DefaultId => "google-docs";
    public string Name => "Google Docs";
    public string Handle => "@GoogleDocs";
    public string Description => "Read, create, and append content to Google Docs documents.";
    public string MarketplaceGroup => "Google Workspace";
    public string IconName => "connector-google-docs";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.OAuthPkce;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        new()
        {
            Name = "get_document",
            Title = "Read Google Doc",
            Description = "Read title and plain text content of a Google Docs document by document_id.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"document_id\":{\"type\":\"string\"}},\"required\":[\"document_id\"]}"
        },
        new()
        {
            Name = "create_document",
            Title = "Create Google Doc",
            Description = "Create a new empty Google Docs document with a title.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"}},\"required\":[\"title\"]}"
        },
        new()
        {
            Name = "append_text",
            Title = "Append text to Google Doc",
            Description = "Append text to the end of an existing Google Docs document.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"document_id\":{\"type\":\"string\"},\"text\":{\"type\":\"string\"}},\"required\":[\"document_id\",\"text\"]}"
        }
    ];

    public Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
        => GoogleOAuthSupport.VerifyUserInfoAsync(_http, config, "Google Docs", cancellationToken);

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, GoogleOAuthSupport.TokenEndpoint, null, cancellationToken);
        if (!okTok) return new ConnectorExecutionResult(true, err);

        try
        {
            switch (actionName.Trim().ToLowerInvariant())
            {
                case "get_document":
                {
                    var docId = GoogleOAuthSupport.RequireString(arguments, "document_id");
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, $"{ApiBase}/{Uri.EscapeDataString(docId)}", token, null, cancellationToken);
                    if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                    var node = JsonNode.Parse(body);
                    var title = node?["title"]?.GetValue<string>() ?? "Untitled";
                    var sb = new StringBuilder();
                    sb.AppendLine($"# {title}");
                    if (node?["body"]?["content"] is JsonArray contentArr)
                    {
                        foreach (var el in contentArr)
                        {
                            if (el?["paragraph"]?["elements"] is JsonArray pEls)
                            {
                                foreach (var pe in pEls)
                                {
                                    var run = pe?["textRun"]?["content"]?.GetValue<string>();
                                    if (!string.IsNullOrEmpty(run)) sb.Append(run);
                                }
                            }
                        }
                    }
                    return new ConnectorExecutionResult(false, GoogleOAuthSupport.Truncate(sb.ToString(), 24000));
                }
                case "create_document":
                {
                    var payload = new JsonObject { ["title"] = GoogleOAuthSupport.RequireString(arguments, "title") };
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, ApiBase, token, payload, cancellationToken);
                    if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                    var id = JsonNode.Parse(body)?["documentId"]?.GetValue<string>() ?? "";
                    return new ConnectorExecutionResult(false, $"Google Doc created (document_id: {id}).");
                }
                case "append_text":
                {
                    var docId = GoogleOAuthSupport.RequireString(arguments, "document_id");
                    var text = GoogleOAuthSupport.RequireString(arguments, "text");
                    var payload = new JsonObject
                    {
                        ["requests"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["insertText"] = new JsonObject
                                {
                                    ["endOfSegmentLocation"] = new JsonObject(),
                                    ["text"] = text
                                }
                            }
                        }
                    };
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, $"{ApiBase}/{Uri.EscapeDataString(docId)}:batchUpdate", token, payload, cancellationToken);
                    return ok
                        ? new ConnectorExecutionResult(false, $"Appended text to document '{docId}'.")
                        : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                }
                default:
                    return new ConnectorExecutionResult(true, $"Unknown Google Docs action: '{actionName}'.");
            }
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"Google Docs action '{actionName}' failed: {ex.Message}");
        }
    }
}

// 4. Google Sheets Connector
public sealed class GoogleSheetsConnectorProvider : IConnectorProvider
{
    public const string Scope = "https://www.googleapis.com/auth/spreadsheets";
    private const string ApiBase = "https://sheets.googleapis.com/v4/spreadsheets";
    private readonly HttpClient _http;

    public GoogleSheetsConnectorProvider(HttpClient http) => _http = http;

    public ConnectorKind Kind => ConnectorKind.GoogleSheets;
    public string DefaultId => "google-sheets";
    public string Name => "Google Sheets";
    public string Handle => "@GoogleSheets";
    public string Description => "Read ranges, update cells, and append rows in Google Sheets spreadsheets.";
    public string MarketplaceGroup => "Google Workspace";
    public string IconName => "connector-google-sheets";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.OAuthPkce;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        new()
        {
            Name = "read_range",
            Title = "Read spreadsheet range",
            Description = "Read cell values from a Google Sheets range (e.g. 'Sheet1!A1:D20').",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"spreadsheet_id\":{\"type\":\"string\"},\"range\":{\"type\":\"string\"}},\"required\":[\"spreadsheet_id\",\"range\"]}"
        },
        new()
        {
            Name = "append_rows",
            Title = "Append rows",
            Description = "Append one or more rows of values to a Google Sheets range.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"spreadsheet_id\":{\"type\":\"string\"},\"range\":{\"type\":\"string\"},\"values\":{\"type\":\"array\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}}},\"required\":[\"spreadsheet_id\",\"range\",\"values\"]}"
        },
        new()
        {
            Name = "update_range",
            Title = "Update spreadsheet range",
            Description = "Overwrite cell values in a specific Google Sheets range.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"spreadsheet_id\":{\"type\":\"string\"},\"range\":{\"type\":\"string\"},\"values\":{\"type\":\"array\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}}},\"required\":[\"spreadsheet_id\",\"range\",\"values\"]}"
        }
    ];

    public Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
        => GoogleOAuthSupport.VerifyUserInfoAsync(_http, config, "Google Sheets", cancellationToken);

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var (okTok, token, _, err) = await OAuthPkceHelper.EnsureValidAccessTokenAsync(_http, config, GoogleOAuthSupport.TokenEndpoint, null, cancellationToken);
        if (!okTok) return new ConnectorExecutionResult(true, err);

        try
        {
            var sheetId = GoogleOAuthSupport.RequireString(arguments, "spreadsheet_id");
            var range = GoogleOAuthSupport.RequireString(arguments, "range");

            switch (actionName.Trim().ToLowerInvariant())
            {
                case "read_range":
                {
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Get, $"{ApiBase}/{Uri.EscapeDataString(sheetId)}/values/{Uri.EscapeDataString(range)}", token, null, cancellationToken);
                    return ok
                        ? new ConnectorExecutionResult(false, GoogleOAuthSupport.Truncate(body, 20000))
                        : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                }
                case "append_rows":
                {
                    var values = arguments["values"]?.DeepClone() ?? new JsonArray();
                    var payload = new JsonObject { ["values"] = values };
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Post, $"{ApiBase}/{Uri.EscapeDataString(sheetId)}/values/{Uri.EscapeDataString(range)}:append?valueInputOption=USER_ENTERED", token, payload, cancellationToken);
                    return ok
                        ? new ConnectorExecutionResult(false, $"Rows appended: {GoogleOAuthSupport.Truncate(body, 1000)}")
                        : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                }
                case "update_range":
                {
                    var values = arguments["values"]?.DeepClone() ?? new JsonArray();
                    var payload = new JsonObject { ["values"] = values };
                    var (ok, body, status) = await GoogleOAuthSupport.SendJsonAsync(_http, HttpMethod.Put, $"{ApiBase}/{Uri.EscapeDataString(sheetId)}/values/{Uri.EscapeDataString(range)}?valueInputOption=USER_ENTERED", token, payload, cancellationToken);
                    return ok
                        ? new ConnectorExecutionResult(false, $"Range updated: {GoogleOAuthSupport.Truncate(body, 1000)}")
                        : new ConnectorExecutionResult(true, $"HTTP {status}: {GoogleOAuthSupport.Truncate(body, 1200)}");
                }
                default:
                    return new ConnectorExecutionResult(true, $"Unknown Google Sheets action: '{actionName}'.");
            }
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"Google Sheets action '{actionName}' failed: {ex.Message}");
        }
    }
}
