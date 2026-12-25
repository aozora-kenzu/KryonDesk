using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Copilot;

// Mengambil & mem-parse kuota realtime GitHub Copilot (%) dari endpoint resmi /copilot_internal/user memakai Fine-Grained PAT
public sealed partial class CopilotQuotaService
{
    private const string QuotaEndpoint = "https://api.github.com/copilot_internal/user";
    private const string UserEndpoint = "https://api.github.com/user";

    private readonly HttpClient _http;
    private readonly AppLogService _log;

    public CopilotQuotaService(HttpClient http, AppLogService log)
    {
        _http = http;
        _log = log;
    }

    public async Task<CopilotQuotaInfo?> TryFetchRealtimeQuotaAsync(string? pat, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pat))
        {
            return null;
        }

        var token = pat.Trim();
        if (token.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase))
        {
            // Classic PAT tidak diterima oleh endpoint internal kuota Copilot
            _log.Warn("Copilot", "Classic PAT (ghp_) is not supported by /copilot_internal/user. Use a Fine-Grained PAT (github_pat_...) for live quota %.");
            return new CopilotQuotaInfo
            {
                PlanLabel = "GitHub Copilot",
                CreditsSummary = "Use Fine-Grained PAT for live %",
                SourceLabel = "Classic PAT unsupported for quota",
                LastUpdated = DateTimeOffset.Now
            };
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, QuotaEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd("KryonDesk/1.0");
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Warn("Copilot", $"Quota endpoint returned HTTP {(int)resp.StatusCode}.");
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            var info = ParseInternalUserJson(json);
            if (info is null) return null;

            var login = await TryFetchLoginAsync(token, ct);
            info.AccountLogin = login ?? string.Empty;
            info.SourceLabel = string.IsNullOrWhiteSpace(login)
                ? "Live GitHub API (PAT)"
                : $"Live GitHub API (PAT: {login})";
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn("Copilot", $"Realtime quota fetch failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> TryFetchLoginAsync(string token, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, UserEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd("KryonDesk/1.0");
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("login", out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    public static CopilotQuotaInfo? ParseInternalUserJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var info = new CopilotQuotaInfo
            {
                LastUpdated = DateTimeOffset.Now,
                SourceLabel = "Live GitHub API"
            };

            var hasPlan = TryGetString(root, "copilot_plan", out var rawPlan)
                          | TryGetString(root, "access_type_sku", out var accessSku);
            if (hasPlan)
            {
                info.PlanLabel = FormatPlanName(rawPlan, accessSku);
            }

            if (TryGetString(root, "quota_reset_date_utc", out var resetUtc) &&
                DateTimeOffset.TryParse(resetUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                info.ResetLabel = $"Resets {dto.ToLocalTime().ToString("MMM d 'at' h:mm tt", CultureInfo.InvariantCulture)}";
            }
            else if (TryGetString(root, "quota_reset_date", out var resetRaw))
            {
                info.ResetLabel = $"Resets {resetRaw}";
            }

            if (TryGetObject(root, "quota_snapshots", out var snapshots))
            {
                JsonElement creditsSnap = default;
                var hasCredits =
                    (TryGetObject(snapshots, "premium_interactions", out creditsSnap) && IsActiveSnapshot(creditsSnap)) ||
                    (TryGetObject(snapshots, "chat", out creditsSnap) && IsActiveSnapshot(creditsSnap));

                if (hasCredits && TryParseSnapshot(creditsSnap, out var isUnlimited, out var usedPct, out var entitlement, out var remaining, out var cu))
                {
                    if (isUnlimited)
                    {
                        info.IsUnlimited = true;
                        info.CreditsPercentUsed = 0;
                        info.CreditsPercentRemaining = 100;
                        info.CreditsSummary = "Unlimited";
                    }
                    else if (usedPct.HasValue)
                    {
                        info.CreditsPercentUsed = usedPct.Value;
                        info.CreditsPercentRemaining = Math.Round(Math.Clamp(100.0 - usedPct.Value, 0, 100), 1);
                        info.CreditsSummary = $"{usedPct.Value:0.#}% used";
                        if (entitlement is > 0 && remaining is >= 0)
                        {
                            var usedCount = Math.Max(0, entitlement.Value - remaining.Value);
                            info.CreditsCountSummary = $"{usedCount:0.#} / {entitlement.Value:0.#} credits ({remaining.Value:0.#} left)";
                        }
                        else if (entitlement is > 0 && cu is >= 0)
                        {
                            var remCount = Math.Max(0, entitlement.Value - cu.Value);
                            info.CreditsCountSummary = $"{cu.Value:0.#} / {entitlement.Value:0.#} credits ({remCount:0.#} left)";
                        }
                    }
                }

                if (TryGetObject(snapshots, "completions", out var inlineSnap) &&
                    IsActiveSnapshot(inlineSnap) &&
                    TryParseSnapshot(inlineSnap, out var inlineUnlim, out var inlinePct, out _, out _, out _))
                {
                    info.InlinePercentUsed = inlineUnlim ? 0 : inlinePct;
                    info.InlineSummary = inlineUnlim ? "Unlimited" : inlinePct.HasValue ? $"{inlinePct.Value:0.#}% used" : string.Empty;
                }
            }
            else if (TryGetObject(root, "limited_user_quotas", out var remObj) &&
                     TryGetObject(root, "monthly_quotas", out var monthObj))
            {
                if (TryComputeLegacy(remObj, monthObj, "chat", out var pct, out var total, out var rem))
                {
                    info.CreditsPercentUsed = pct;
                    info.CreditsPercentRemaining = Math.Round(Math.Clamp(100.0 - pct, 0, 100), 1);
                    info.CreditsSummary = $"{pct:0.#}% used";
                    info.CreditsCountSummary = $"{Math.Max(0, total - rem):0.#} / {total:0.#} requests ({rem:0.#} left)";
                }
                if (TryComputeLegacy(remObj, monthObj, "completions", out var compPct, out _, out _))
                {
                    info.InlinePercentUsed = compPct;
                    info.InlineSummary = $"{compPct:0.#}% used";
                }
            }

            return hasPlan || info.HasQuota || info.InlinePercentUsed.HasValue ? info : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static CopilotQuotaInfo ParseCliUsageFallback(string? rawText)
    {
        var text = (rawText ?? string.Empty).Trim();
        var info = new CopilotQuotaInfo
        {
            LastUpdated = DateTimeOffset.Now,
            SourceLabel = "Copilot CLI (/usage)"
        };

        var pctMatch = PercentRegex().Match(text);
        if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            info.CreditsPercentUsed = Math.Clamp(pct, 0, 100);
            info.CreditsPercentRemaining = Math.Round(100.0 - info.CreditsPercentUsed.Value, 1);
            info.CreditsSummary = $"{info.CreditsPercentUsed.Value:0.#}% used";
            return info;
        }

        var ratioMatch = RatioRegex().Match(text);
        if (ratioMatch.Success &&
            double.TryParse(ratioMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var used) &&
            double.TryParse(ratioMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var total) &&
            total > 0)
        {
            var computed = Math.Round(Math.Clamp((used / total) * 100.0, 0, 100), 1);
            info.CreditsPercentUsed = computed;
            info.CreditsPercentRemaining = Math.Round(100.0 - computed, 1);
            info.CreditsSummary = $"{computed:0.#}% used";
            info.CreditsCountSummary = $"{used:0.#} / {total:0.#} premium requests";
        }

        return info;
    }

    private static string FormatPlanName(string rawPlan, string accessSku)
    {
        if (!string.IsNullOrWhiteSpace(accessSku))
        {
            if (accessSku.Contains("free", StringComparison.OrdinalIgnoreCase)) return "Copilot Free";
            if (accessSku.Contains("pro_plus", StringComparison.OrdinalIgnoreCase)) return "Copilot Pro+";
        }

        return rawPlan.Trim().ToLowerInvariant() switch
        {
            "free" => "Copilot Free",
            "individual" or "pro" => "Copilot Pro",
            "pro_plus" or "pro+" => "Copilot Pro+",
            "business" => "Copilot Business",
            "enterprise" => "Copilot Enterprise",
            "" => "GitHub Copilot",
            var other => $"Copilot {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(other.Replace('_', ' '))}"
        };
    }

    private static bool IsActiveSnapshot(JsonElement snap)
    {
        if (snap.TryGetProperty("unlimited", out var u) && u.ValueKind == JsonValueKind.True) return true;
        if (snap.TryGetProperty("has_quota", out var h) && h.ValueKind == JsonValueKind.False) return false;
        if (TryGetDouble(snap, "entitlement", out var ent) && ent <= 0) return false;
        return true;
    }

    private static bool TryParseSnapshot(
        JsonElement snap,
        out bool isUnlimited,
        out double? usedPct,
        out double? entitlement,
        out double? remaining,
        out double? creditsUsed)
    {
        isUnlimited = snap.TryGetProperty("unlimited", out var u) && u.ValueKind == JsonValueKind.True;
        entitlement = TryGetDouble(snap, "entitlement", out var ent) ? ent : null;
        remaining = TryGetDouble(snap, "remaining", out var rem) ? rem : null;
        creditsUsed = TryGetDouble(snap, "credits_used", out var cu) ? cu : null;

        if (isUnlimited)
        {
            usedPct = 0;
            return true;
        }
        if (entitlement is > 0 && remaining is >= 0)
        {
            usedPct = Math.Round(Math.Clamp(((entitlement.Value - remaining.Value) / entitlement.Value) * 100.0, 0, 100), 1);
            return true;
        }
        if (entitlement is > 0 && creditsUsed is >= 0)
        {
            // Fallback perhitungan persentase jika respons API hanya menyertakan entitlement + credits_used
            usedPct = Math.Round(Math.Clamp((creditsUsed.Value / entitlement.Value) * 100.0, 0, 100), 1);
            return true;
        }
        if (TryGetDouble(snap, "percent_remaining", out var pctRem))
        {
            usedPct = Math.Round(Math.Clamp(100.0 - pctRem, 0, 100), 1);
            return true;
        }
        usedPct = null;
        return false;
    }

    private static bool TryComputeLegacy(JsonElement remObj, JsonElement monthObj, string key, out double usedPct, out double total, out double rem)
    {
        usedPct = 0; total = 0; rem = 0;
        if (!TryGetDouble(remObj, key, out rem) || !TryGetDouble(monthObj, key, out total) || total <= 0) return false;
        usedPct = Math.Round(Math.Clamp(((total - rem) / total) * 100.0, 0, 100), 1);
        return true;
    }

    private static bool TryGetObject(JsonElement el, string name, out JsonElement child)
    {
        if (el.TryGetProperty(name, out child) && child.ValueKind == JsonValueKind.Object) return true;
        child = default;
        return false;
    }

    private static bool TryGetString(JsonElement el, string name, out string val)
    {
        if (el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
        {
            val = p.GetString()!.Trim();
            return true;
        }
        val = string.Empty;
        return false;
    }

    private static bool TryGetDouble(JsonElement el, string name, out double val)
    {
        if (el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out val)) return true;
        val = 0;
        return false;
    }

    [GeneratedRegex(@"(?i)(\d+(?:\.\d+)?)\s*%\s*(?:used|of|consumed|credits)?")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"(?i)(\d+(?:\.\d+)?)\s*(?:/|of)\s*(\d+(?:\.\d+)?)\s*(?:premium|credits|requests)?")]
    private static partial Regex RatioRegex();
}
