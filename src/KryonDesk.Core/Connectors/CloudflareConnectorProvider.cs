using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Connectors;

// Built-in native Connector untuk Cloudflare API v4 (Zones, DNS, Pages, Workers, R2) dengan API Token terenkripsi DPAPI
public sealed class CloudflareConnectorProvider : IConnectorProvider
{
    private const string ApiBase = "https://api.cloudflare.com/client/v4";
    private readonly HttpClient _http;

    public CloudflareConnectorProvider(HttpClient http)
    {
        _http = http;
    }

    public ConnectorKind Kind => ConnectorKind.Cloudflare;
    public string DefaultId => "cloudflare";
    public string Name => "Cloudflare";
    public string Handle => "@Cloudflare";
    public string Description => "Manage DNS records, inspect zones, purge cache, and inspect Cloudflare Pages, Workers, and R2 buckets.";
    public string MarketplaceGroup => "Cloud & Infrastructure";
    public string IconName => "connector-cloudflare";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.ApiToken;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        // Read actions
        new()
        {
            Name = "verify_token",
            Title = "Verify API token",
            Description = "Verify the configured Cloudflare API token status.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
        },
        new()
        {
            Name = "list_zones",
            Title = "List zones (domains)",
            Description = "List Cloudflare zones (domains) accessible with the API token.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"description\":\"Optional domain name filter\"},\"per_page\":{\"type\":\"integer\"}}}"
        },
        new()
        {
            Name = "list_dns_records",
            Title = "List DNS records",
            Description = "List DNS records for a specific Cloudflare zone ID.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"zone_id\":{\"type\":\"string\"},\"type\":{\"type\":\"string\",\"description\":\"Optional record type (A, AAAA, CNAME, TXT, MX)\"},\"name\":{\"type\":\"string\"}},\"required\":[\"zone_id\"]}"
        },
        new()
        {
            Name = "list_pages_projects",
            Title = "List Cloudflare Pages projects",
            Description = "List Cloudflare Pages projects under an account ID.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"account_id\":{\"type\":\"string\",\"description\":\"Optional if default account_id is configured\"}}}"
        },
        new()
        {
            Name = "list_workers_scripts",
            Title = "List Workers scripts",
            Description = "List Cloudflare Workers scripts under an account ID.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"account_id\":{\"type\":\"string\",\"description\":\"Optional if default account_id is configured\"}}}"
        },
        new()
        {
            Name = "list_r2_buckets",
            Title = "List R2 storage buckets",
            Description = "List Cloudflare R2 object storage buckets under an account ID.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"account_id\":{\"type\":\"string\",\"description\":\"Optional if default account_id is configured\"}}}"
        },

        // Write / delete actions
        new()
        {
            Name = "create_dns_record",
            Title = "Create DNS record",
            Description = "Create a new DNS record in a Cloudflare zone.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"zone_id\":{\"type\":\"string\"},\"type\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"ttl\":{\"type\":\"integer\",\"description\":\"1 = Automatic\"},\"proxied\":{\"type\":\"boolean\"}},\"required\":[\"zone_id\",\"type\",\"name\",\"content\"]}"
        },
        new()
        {
            Name = "update_dns_record",
            Title = "Update DNS record",
            Description = "Update an existing DNS record in a Cloudflare zone.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"zone_id\":{\"type\":\"string\"},\"record_id\":{\"type\":\"string\"},\"type\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"ttl\":{\"type\":\"integer\"},\"proxied\":{\"type\":\"boolean\"}},\"required\":[\"zone_id\",\"record_id\",\"type\",\"name\",\"content\"]}"
        },
        new()
        {
            Name = "delete_dns_record",
            Title = "Delete DNS record",
            Description = "Permanently delete a DNS record from a Cloudflare zone.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"zone_id\":{\"type\":\"string\"},\"record_id\":{\"type\":\"string\"}},\"required\":[\"zone_id\",\"record_id\"]}"
        },
        new()
        {
            Name = "purge_zone_cache",
            Title = "Purge zone cache",
            Description = "Purge cached files (or entire cache with purge_everything=true) for a Cloudflare zone.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"zone_id\":{\"type\":\"string\"},\"purge_everything\":{\"type\":\"boolean\"},\"files\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"zone_id\"]}"
        },
        new()
        {
            Name = "delete_worker_script",
            Title = "Delete Worker script",
            Description = "Delete a Cloudflare Worker script from an account.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"account_id\":{\"type\":\"string\"},\"script_name\":{\"type\":\"string\"}},\"required\":[\"script_name\"]}"
        }
    ];

    public async Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
    {
        var token = ResolveToken(config);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ConnectorTestResult(false, string.Empty, "Cloudflare API Token is required.");
        }

        var (ok, body, status) = await SendAsync(HttpMethod.Get, "/user/tokens/verify", token, null, cancellationToken);
        if (!ok)
        {
            return new ConnectorTestResult(false, string.Empty, $"Cloudflare token verification failed ({status}): {Truncate(body, 200)}");
        }

        try
        {
            var node = JsonNode.Parse(body);
            var tokenStatus = node?["result"]?["status"]?.GetValue<string>() ?? "active";
            var accountId = ResolveAccountId(config, null);
            var label = string.IsNullOrWhiteSpace(accountId) ? $"Token {tokenStatus}" : $"Account {accountId[..Math.Min(8, accountId.Length)]}… ({tokenStatus})";
            return new ConnectorTestResult(true, label, $"Cloudflare API token verified ({tokenStatus}).");
        }
        catch
        {
            return new ConnectorTestResult(true, "Cloudflare API", "Cloudflare API token verified.");
        }
    }

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var token = ResolveToken(config);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ConnectorExecutionResult(true, "Cloudflare connector is not configured with an API Token.");
        }

        try
        {
            return actionName.Trim().ToLowerInvariant() switch
            {
                "verify_token" => await SendFormattedAsync(HttpMethod.Get, "/user/tokens/verify", token, null, cancellationToken),
                "list_zones" => await ListZonesAsync(token, arguments, cancellationToken),
                "list_dns_records" => await ListDnsRecordsAsync(token, arguments, cancellationToken),
                "list_pages_projects" => await ListAccountResourceAsync(config, token, arguments, "pages/projects", "Pages projects", cancellationToken),
                "list_workers_scripts" => await ListAccountResourceAsync(config, token, arguments, "workers/scripts", "Workers scripts", cancellationToken),
                "list_r2_buckets" => await ListAccountResourceAsync(config, token, arguments, "r2/buckets", "R2 buckets", cancellationToken),
                "create_dns_record" => await CreateDnsRecordAsync(token, arguments, cancellationToken),
                "update_dns_record" => await UpdateDnsRecordAsync(token, arguments, cancellationToken),
                "delete_dns_record" => await DeleteDnsRecordAsync(token, arguments, cancellationToken),
                "purge_zone_cache" => await PurgeZoneCacheAsync(token, arguments, cancellationToken),
                "delete_worker_script" => await DeleteWorkerScriptAsync(config, token, arguments, cancellationToken),
                _ => new ConnectorExecutionResult(true, $"Unknown Cloudflare action: '{actionName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"Cloudflare action '{actionName}' failed: {ex.Message}");
        }
    }

    private async Task<ConnectorExecutionResult> ListZonesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var perPage = Math.Clamp(GetInt(args, "per_page", 25), 1, 50);
        var name = GetString(args, "name", "");
        var q = $"?per_page={perPage}" + (string.IsNullOrWhiteSpace(name) ? "" : $"&name={Uri.EscapeDataString(name)}");

        var (ok, body, status) = await SendAsync(HttpMethod.Get, "/zones" + q, token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var results = JsonNode.Parse(body)?["result"] as JsonArray;
        if (results is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var z in results)
        {
            var id = z?["id"]?.GetValue<string>() ?? "";
            var domain = z?["name"]?.GetValue<string>() ?? "";
            var st = z?["status"]?.GetValue<string>() ?? "";
            sb.AppendLine($"- {domain} (zone_id: {id}, status: {st})");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No Cloudflare zones found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ListDnsRecordsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var zoneId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "zone_id"), "zone_id");
        var type = GetString(args, "type", "");
        var name = GetString(args, "name", "");
        var query = new List<string> { "per_page=100" };
        if (!string.IsNullOrWhiteSpace(type)) query.Add($"type={Uri.EscapeDataString(type)}");
        if (!string.IsNullOrWhiteSpace(name)) query.Add($"name={Uri.EscapeDataString(name)}");

        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/zones/{zoneId}/dns_records?{string.Join('&', query)}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var results = JsonNode.Parse(body)?["result"] as JsonArray;
        if (results is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var rec in results)
        {
            var id = rec?["id"]?.GetValue<string>() ?? "";
            var rType = rec?["type"]?.GetValue<string>() ?? "";
            var rName = rec?["name"]?.GetValue<string>() ?? "";
            var content = rec?["content"]?.GetValue<string>() ?? "";
            var proxied = rec?["proxied"]?.GetValue<bool>() == true ? "proxied" : "dns-only";
            sb.AppendLine($"- [{rType}] {rName} -> {content} ({proxied}, id: {id})");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No DNS records found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ListAccountResourceAsync(
        ConnectorConfig config,
        string token,
        JsonObject args,
        string subPath,
        string label,
        CancellationToken ct)
    {
        var accountId = ResolveAccountId(config, args);
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return new ConnectorExecutionResult(true, "account_id is required (pass it as an argument or configure default Account ID in Cloudflare Connector settings).");
        }
        var encodedAccountId = ConnectorPathValidator.ValidateAndEncodeSegment(accountId, "account_id");

        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/accounts/{encodedAccountId}/{subPath}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        return new ConnectorExecutionResult(false, $"{label} (account {accountId}):\n{Truncate(body, 14000)}");
    }

    private async Task<ConnectorExecutionResult> CreateDnsRecordAsync(string token, JsonObject args, CancellationToken ct)
    {
        var zoneId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "zone_id"), "zone_id");
        var payload = new JsonObject
        {
            ["type"] = RequireString(args, "type").ToUpperInvariant(),
            ["name"] = RequireString(args, "name"),
            ["content"] = RequireString(args, "content"),
            ["ttl"] = GetInt(args, "ttl", 1),
            ["proxied"] = GetBool(args, "proxied", false)
        };
        return await SendFormattedAsync(HttpMethod.Post, $"/zones/{zoneId}/dns_records", token, payload, ct);
    }

    private async Task<ConnectorExecutionResult> UpdateDnsRecordAsync(string token, JsonObject args, CancellationToken ct)
    {
        var zoneId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "zone_id"), "zone_id");
        var recordId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "record_id"), "record_id");
        var payload = new JsonObject
        {
            ["type"] = RequireString(args, "type").ToUpperInvariant(),
            ["name"] = RequireString(args, "name"),
            ["content"] = RequireString(args, "content"),
            ["ttl"] = GetInt(args, "ttl", 1),
            ["proxied"] = GetBool(args, "proxied", false)
        };
        return await SendFormattedAsync(HttpMethod.Put, $"/zones/{zoneId}/dns_records/{recordId}", token, payload, ct);
    }

    private async Task<ConnectorExecutionResult> DeleteDnsRecordAsync(string token, JsonObject args, CancellationToken ct)
    {
        var zoneId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "zone_id"), "zone_id");
        var recordId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "record_id"), "record_id");
        return await SendFormattedAsync(HttpMethod.Delete, $"/zones/{zoneId}/dns_records/{recordId}", token, null, ct);
    }

    private async Task<ConnectorExecutionResult> PurgeZoneCacheAsync(string token, JsonObject args, CancellationToken ct)
    {
        var zoneId = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "zone_id"), "zone_id");
        var payload = new JsonObject();
        if (args["files"] is JsonArray files && files.Count > 0)
        {
            payload["files"] = files.DeepClone();
        }
        else
        {
            payload["purge_everything"] = GetBool(args, "purge_everything", true);
        }

        return await SendFormattedAsync(HttpMethod.Post, $"/zones/{zoneId}/purge_cache", token, payload, ct);
    }

    private async Task<ConnectorExecutionResult> DeleteWorkerScriptAsync(ConnectorConfig config, string token, JsonObject args, CancellationToken ct)
    {
        var accountId = ResolveAccountId(config, args);
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return new ConnectorExecutionResult(true, "account_id is required.");
        }
        var encodedAccountId = ConnectorPathValidator.ValidateAndEncodeSegment(accountId, "account_id");
        var scriptName = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "script_name"), "script_name");
        return await SendFormattedAsync(HttpMethod.Delete, $"/accounts/{encodedAccountId}/workers/scripts/{scriptName}", token, null, ct);
    }

    private async Task<ConnectorExecutionResult> SendFormattedAsync(HttpMethod method, string relativePath, string token, JsonObject? payload, CancellationToken ct)
    {
        var (ok, body, status) = await SendAsync(method, relativePath, token, payload, ct);
        return ok
            ? new ConnectorExecutionResult(false, Truncate(body, 14000))
            : new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1500)}");
    }

    private async Task<(bool Ok, string Body, int StatusCode)> SendAsync(
        HttpMethod method,
        string relativePath,
        string token,
        JsonObject? payload,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, ApiBase + relativePath);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd($"KryonDesk/{GitHubUpdateService.CurrentVersion}");

        if (payload is not null)
        {
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return (resp.IsSuccessStatusCode, text, (int)resp.StatusCode);
    }

    private static string ResolveToken(ConnectorConfig config)
        => config.EncryptedSecrets.TryGetValue("token", out var enc) ? DpapiSecretStore.Decrypt(enc) : string.Empty;

    private static string ResolveAccountId(ConnectorConfig config, JsonObject? args)
    {
        var fromArg = args is null ? "" : GetString(args, "account_id", "");
        if (!string.IsNullOrWhiteSpace(fromArg)) return fromArg;
        return config.Settings.TryGetValue("account_id", out var saved) ? saved.Trim() : string.Empty;
    }

    private static string RequireString(JsonObject args, string key)
    {
        var value = GetString(args, key, "");
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"Missing required parameter '{key}'.");
        return value;
    }

    private static string GetString(JsonObject args, string key, string fallback)
        => args[key]?.GetValue<string>()?.Trim() is { Length: > 0 } val ? val : fallback;

    private static int GetInt(JsonObject args, string key, int fallback)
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

    private static bool GetBool(JsonObject args, string key, bool fallback)
    {
        try
        {
            var node = args[key];
            if (node is null) return fallback;
            if (node.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return node.GetValue<bool>();
            return bool.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
        }
        catch { return fallback; }
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "\n...[truncated]";
}
