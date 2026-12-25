using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Agy;

// Mengambil dan mem-parse kuota realtime Antigravity CLI via `agy usage --json` untuk profil akun spesifik
public sealed partial class AgyUsageService
{
    private readonly AgyCliBinaryService _binaryService;
    private readonly AppLogService _log;

    public AgyUsageService(AgyCliBinaryService binaryService, AppLogService log)
    {
        _binaryService = binaryService;
        _log = log;
    }

    public async Task<AgyQuotaInfo?> TryFetchRealtimeQuotaAsync(
        string? accountId = null,
        string? customExecutablePath = null,
        CancellationToken ct = default)
    {
        var binary = await _binaryService.DetectAsync(customExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            return null;
        }

        try
        {
            var isolatedHome = AgyCliBinaryService.EnsureAccountHomePrepared(_binaryService.Paths, accountId);
            var (code, stdout, stderr) = await AgyCliBinaryService.RunQuickAsync(
                binary.ExecutablePath,
                ["usage", "--json"],
                timeoutSeconds: 20,
                ct,
                isolatedHomeDir: isolatedHome);

            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                var parsed = ParseUsageJson(stdout);
                if (parsed is not null)
                {
                    return parsed;
                }
            }

            // Fallback ke output teks `agy usage` jika versi CLI lama atau format non-JSON
            var (textCode, textOut, textErr) = await AgyCliBinaryService.RunQuickAsync(
                binary.ExecutablePath,
                ["usage"],
                timeoutSeconds: 20,
                ct,
                isolatedHomeDir: isolatedHome);

            var rawText = !string.IsNullOrWhiteSpace(textOut) ? textOut : (!string.IsNullOrWhiteSpace(stdout) ? stdout : (!string.IsNullOrWhiteSpace(textErr) ? textErr : stderr));
            if (textCode == 0 && !string.IsNullOrWhiteSpace(rawText))
            {
                return ParseUsageText(rawText);
            }

            if (!string.IsNullOrWhiteSpace(rawText) &&
                (rawText.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
                 rawText.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                 rawText.Contains("auth", StringComparison.OrdinalIgnoreCase)))
            {
                return new AgyQuotaInfo
                {
                    PlanLabel = "Antigravity CLI",
                    PrimarySummary = "Sign in to Antigravity CLI to view live quota",
                    SourceLabel = "Not signed in",
                    LastUpdated = DateTimeOffset.Now
                };
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn("AgyUsage", $"Failed to fetch Antigravity CLI quota: {ex.Message}");
            return null;
        }
    }

    public static AgyQuotaInfo? ParseUsageJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = TryExtractJsonDocument(json);
            if (doc is null) return null;
            var root = doc.RootElement;

            var info = new AgyQuotaInfo
            {
                PlanLabel = "Antigravity CLI",
                SourceLabel = "Live agy usage --json",
                LastUpdated = DateTimeOffset.Now
            };

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetString(root, out var plan, "plan", "planName", "tier", "subscription"))
                {
                    info.PlanLabel = FormatPlanName(plan);
                }

                if (TryGetString(root, out var email, "email", "account", "user", "accountEmail"))
                {
                    info.AccountEmail = email;
                }

                if (root.TryGetProperty("unlimited", out var unlimEl) && unlimEl.ValueKind == JsonValueKind.True)
                {
                    info.IsUnlimited = true;
                    info.PrimaryPercentUsed = 0;
                    info.PrimaryPercentRemaining = 100;
                    info.PrimarySummary = "Unlimited";
                }

                // Format resmi agy v1.6+: command.data.groups[*].buckets[*]
                if (root.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.Object &&
                    cmdEl.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(dataEl, out var dataPlan, "plan", "planName", "tier"))
                    {
                        info.PlanLabel = FormatPlanName(dataPlan);
                    }
                    if (dataEl.TryGetProperty("groups", out var cmdGroups) && cmdGroups.ValueKind == JsonValueKind.Array)
                    {
                        ParseGroupsArray(cmdGroups, info);
                    }
                }

                if (info.Groups.Count == 0 && info.Buckets.Count == 0)
                {
                    if (root.TryGetProperty("groups", out var rootGroups) && rootGroups.ValueKind == JsonValueKind.Array)
                    {
                        ParseGroupsArray(rootGroups, info);
                    }
                }

                if (info.Buckets.Count == 0)
                {
                    foreach (var arrKey in new[] { "quotas", "limits", "buckets", "models", "entries", "items", "data" })
                    {
                        if (root.TryGetProperty(arrKey, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in arr.EnumerateArray())
                            {
                                var bucket = ParseBucket(item, groupNameOverride: null);
                                if (bucket is not null)
                                {
                                    AddBucketToGroups(info, bucket);
                                }
                            }
                            if (info.Buckets.Count > 0)
                            {
                                break;
                            }
                        }
                    }
                }

                if (info.Buckets.Count == 0 && TryGetString(root, out var respText, "response"))
                {
                    var fromText = ParseUsageText(respText);
                    info.Groups.AddRange(fromText.Groups);
                    info.Buckets.AddRange(fromText.Buckets);
                }

                if (info.Buckets.Count == 0)
                {
                    var rootBucket = ParseBucket(root, groupNameOverride: null);
                    if (rootBucket is not null && (rootBucket.PercentRemaining.HasValue || rootBucket.PercentUsed.HasValue))
                    {
                        AddBucketToGroups(info, rootBucket);
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    var bucket = ParseBucket(item, groupNameOverride: null);
                    if (bucket is not null)
                    {
                        AddBucketToGroups(info, bucket);
                    }
                }
            }

            PopulatePrimarySummary(info);
            return info.HasQuota || !string.IsNullOrWhiteSpace(info.AccountEmail) ? info : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AgyQuotaInfo ParseUsageText(string? rawText)
    {
        var clean = AnsiRegex().Replace(rawText ?? string.Empty, string.Empty).Trim();
        var info = new AgyQuotaInfo
        {
            PlanLabel = "Antigravity CLI",
            SourceLabel = "Live agy usage",
            LastUpdated = DateTimeOffset.Now
        };

        foreach (var rawLine in clean.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var tabCols = line.Split('\t');
            if (tabCols.Length >= 3)
            {
                var grpName = tabCols[0].Trim();
                var rawWindow = tabCols[1].Trim();
                var pctMatchTsv = PercentRegex().Match(tabCols[2]);
                if (pctMatchTsv.Success && double.TryParse(pctMatchTsv.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pctVal))
                {
                    var clamped = Math.Clamp(pctVal, 0, 100);
                    var isUsedTsv = rawWindow.Contains("used", StringComparison.OrdinalIgnoreCase) &&
                                    !rawWindow.Contains("remaining", StringComparison.OrdinalIgnoreCase) &&
                                    !rawWindow.Contains("left", StringComparison.OrdinalIgnoreCase);
                    var remPct = isUsedTsv ? Math.Round(100.0 - clamped, 1) : clamped;
                    var usedPct = isUsedTsv ? clamped : Math.Round(100.0 - clamped, 1);
                    var resetRaw = tabCols.Length >= 4 ? tabCols[3].Trim() : string.Empty;

                    var bucket = new AgyQuotaBucket
                    {
                        GroupName = string.IsNullOrWhiteSpace(grpName) ? "Model Quotas" : grpName,
                        Label = FormatWindowLabel(rawWindow, rawWindow),
                        WindowLabel = rawWindow,
                        PercentRemaining = remPct,
                        PercentUsed = usedPct,
                        ResetLabel = remPct < 99.5 ? FormatResetTime(resetRaw) : string.Empty,
                        Summary = $"{Math.Round(remPct):0}% left"
                    };
                    AddBucketToGroups(info, bucket);
                    continue;
                }
            }

            var pctMatch = PercentRegex().Match(line);
            if (!pctMatch.Success) continue;

            if (!double.TryParse(pctMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                continue;
            }

            pct = Math.Clamp(pct, 0, 100);
            var isUsed = line.Contains("used", StringComparison.OrdinalIgnoreCase) &&
                         !line.Contains("left", StringComparison.OrdinalIgnoreCase) &&
                         !line.Contains("remaining", StringComparison.OrdinalIgnoreCase);

            var labelPart = line[..pctMatch.Index].Trim(' ', ':', '-', '|', '•', '*');
            if (string.IsNullOrWhiteSpace(labelPart))
            {
                labelPart = $"Model Group {info.Buckets.Count + 1}";
            }

            var resetMatch = ResetRegex().Match(line);
            var resetLabel = resetMatch.Success ? resetMatch.Value.Trim() : string.Empty;
            var remainingPct = isUsed ? Math.Round(100.0 - pct, 1) : pct;

            var fallbackBucket = new AgyQuotaBucket
            {
                GroupName = "Model Quotas",
                Label = labelPart,
                PercentUsed = isUsed ? pct : Math.Round(100.0 - pct, 1),
                PercentRemaining = remainingPct,
                ResetLabel = remainingPct < 99.5 ? resetLabel : string.Empty,
                Summary = $"{Math.Round(remainingPct):0}% left"
            };
            AddBucketToGroups(info, fallbackBucket);
        }

        PopulatePrimarySummary(info);
        if (!info.HasQuota && !string.IsNullOrWhiteSpace(clean))
        {
            info.PrimarySummary = clean.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "Quota check returned no percentages.";
        }

        return info;
    }

    private static void ParseGroupsArray(JsonElement groupsArr, AgyQuotaInfo info)
    {
        foreach (var grpEl in groupsArr.EnumerateArray())
        {
            if (grpEl.ValueKind != JsonValueKind.Object) continue;
            TryGetString(grpEl, out var grpName, "name", "label", "group", "id");
            TryGetString(grpEl, out var grpDesc, "description");
            if (string.IsNullOrWhiteSpace(grpName)) grpName = "Model Quotas";

            if (grpEl.TryGetProperty("buckets", out var bucketsArr) && bucketsArr.ValueKind == JsonValueKind.Array)
            {
                var group = new AgyQuotaGroup
                {
                    Name = grpName,
                    Description = grpDesc
                };

                foreach (var bEl in bucketsArr.EnumerateArray())
                {
                    var bucket = ParseBucket(bEl, grpName);
                    if (bucket is not null)
                    {
                        group.Buckets.Add(bucket);
                        info.Buckets.Add(bucket);
                    }
                }

                if (group.Buckets.Count > 0)
                {
                    info.Groups.Add(group);
                }
            }
            else
            {
                var single = ParseBucket(grpEl, null);
                if (single is not null)
                {
                    AddBucketToGroups(info, single);
                }
            }
        }
    }

    private static void AddBucketToGroups(AgyQuotaInfo info, AgyQuotaBucket bucket)
    {
        info.Buckets.Add(bucket);
        var grpName = string.IsNullOrWhiteSpace(bucket.GroupName) ? "Model Quotas" : bucket.GroupName;
        var existing = info.Groups.FirstOrDefault(g => g.Name.Equals(grpName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new AgyQuotaGroup { Name = grpName };
            info.Groups.Add(existing);
        }
        existing.Buckets.Add(bucket);
    }

    private static AgyQuotaBucket? ParseBucket(JsonElement el, string? groupNameOverride)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        TryGetString(el, out var modelGroup, "modelGroup", "group", "category");
        TryGetString(el, out var rawName, "name", "label", "model", "id");
        TryGetString(el, out var window, "window", "period", "limitType", "interval", "limit");
        TryGetString(el, out var resetRaw, "resetsAt", "resetAt", "resetTime", "reset_time", "resetsIn", "resetIn", "reset");

        double? remainingPct = null;
        double? usedPct = null;

        if (TryGetDoubleWithKey(el, out var remPct, out var remKey, "percentRemaining", "remainingPercent", "remaining_percent", "remainingFraction", "remaining_fraction", "leftPercent", "left_percent"))
        {
            var isFractionKey = remKey.Contains("fraction", StringComparison.OrdinalIgnoreCase);
            remainingPct = isFractionKey
                ? Math.Round(Math.Clamp(remPct, 0.0, 1.0) * 100.0, 1)
                : Math.Round(Math.Clamp(remPct, 0, 100), 1);
            usedPct = Math.Round(Math.Clamp(100.0 - remainingPct.Value, 0, 100), 1);
        }
        else if (TryGetDoubleWithKey(el, out var uPct, out var usedKey, "percentUsed", "usedPercent", "used_percent", "usagePercent", "usage_percent", "usedFraction", "used_fraction"))
        {
            var isFractionKey = usedKey.Contains("fraction", StringComparison.OrdinalIgnoreCase);
            usedPct = isFractionKey
                ? Math.Round(Math.Clamp(uPct, 0.0, 1.0) * 100.0, 1)
                : Math.Round(Math.Clamp(uPct, 0, 100), 1);
            remainingPct = Math.Round(Math.Clamp(100.0 - usedPct.Value, 0, 100), 1);
        }
        else if (TryGetDouble(el, out var remVal, "remaining", "left") &&
                 TryGetDouble(el, out var totVal, "total", "entitlement", "max", "quota") &&
                 totVal > 0)
        {
            remainingPct = Math.Round(Math.Clamp((remVal / totVal) * 100.0, 0, 100), 1);
            usedPct = Math.Round(Math.Clamp(100.0 - remainingPct.Value, 0, 100), 1);
        }
        else if (TryGetDouble(el, out var usedVal, "used", "consumed") &&
                 TryGetDouble(el, out var maxVal, "total", "entitlement", "max", "quota") &&
                 maxVal > 0)
        {
            usedPct = Math.Round(Math.Clamp((usedVal / maxVal) * 100.0, 0, 100), 1);
            remainingPct = Math.Round(Math.Clamp(100.0 - usedPct.Value, 0, 100), 1);
        }

        if (!remainingPct.HasValue && !usedPct.HasValue)
        {
            return null;
        }

        var effGroup = !string.IsNullOrWhiteSpace(groupNameOverride)
            ? groupNameOverride.Trim()
            : (!string.IsNullOrWhiteSpace(modelGroup) ? modelGroup.Trim() : "Model Quotas");

        var label = FormatWindowLabel(window, rawName);
        var resetLabel = (remainingPct ?? (100.0 - (usedPct ?? 0.0))) < 99.5
            ? FormatResetTime(resetRaw)
            : string.Empty;

        return new AgyQuotaBucket
        {
            GroupName = effGroup,
            Label = label,
            WindowLabel = window,
            PercentRemaining = remainingPct,
            PercentUsed = usedPct,
            ResetLabel = resetLabel,
            Summary = remainingPct.HasValue ? $"{Math.Round(remainingPct.Value):0}% left" : $"{Math.Round(usedPct!.Value):0}% used"
        };
    }

    private static string FormatWindowLabel(string window, string rawName)
    {
        var probe = $"{window} {rawName}".ToLowerInvariant();
        if (probe.Contains("weekly") || probe.Contains("week")) return "Weekly limit";
        if (probe.Contains("5h") || probe.Contains("five hour") || probe.Contains("5 hour") || probe.Contains("5-hour")) return "5h limit";
        if (probe.Contains("daily") || probe.Contains("24h")) return "Daily limit";
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            return rawName.Replace(" Remaining", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }
        return string.IsNullOrWhiteSpace(window) ? "Limit" : window;
    }

    private static void PopulatePrimarySummary(AgyQuotaInfo info)
    {
        if (info.IsUnlimited)
        {
            info.PrimaryPercentUsed = 0;
            info.PrimaryPercentRemaining = 100;
            info.PrimarySummary = "Unlimited";
            return;
        }

        if (info.Buckets.Count == 0) return;

        var mostConstrained = info.Buckets
            .OrderBy(b => b.EffectiveRemainingPercent)
            .First();

        info.PrimaryPercentRemaining = mostConstrained.PercentRemaining;
        info.PrimaryPercentUsed = mostConstrained.PercentUsed;
        var grpPrefix = string.IsNullOrWhiteSpace(mostConstrained.GroupName) ? string.Empty : $"{mostConstrained.GroupName} · ";
        info.PrimarySummary = $"{grpPrefix}{mostConstrained.Label}: {mostConstrained.RemainingText}";
        info.PrimaryDetail = string.Join("  ·  ", info.Buckets.Take(2).Select(b => $"{b.GroupName} ({b.Label}): {b.RemainingText}"));
        info.ResetLabel = mostConstrained.ResetLabel;
    }

    internal static JsonDocument? TryExtractJsonDocument(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;

        if (trimmed[0] is '{' or '[')
        {
            try
            {
                var direct = JsonDocument.Parse(trimmed);
                if (IsValidUsageJsonRoot(direct.RootElement))
                {
                    return direct;
                }
                direct.Dispose();
            }
            catch (JsonException) { }
        }

        var utf8 = Encoding.UTF8.GetBytes(trimmed);
        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];
            if (b != (byte)'{' && b != (byte)'[') continue;

            try
            {
                var reader = new Utf8JsonReader(utf8.AsSpan(i), isFinalBlock: true, state: default);
                if (reader.Read() &&
                    (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray) &&
                    reader.TrySkip())
                {
                    var consumed = (int)reader.BytesConsumed;
                    var candidate = JsonDocument.Parse(utf8.AsMemory(i, consumed));
                    // Tolak array primitif seperti "[2026]" agar prefix log tidak menelan objek/array kuota sebenarnya
                    if (IsValidUsageJsonRoot(candidate.RootElement))
                    {
                        return candidate;
                    }
                    candidate.Dispose();
                }
            }
            catch (JsonException) { }
        }

        return null;
    }

    private static bool IsValidUsageJsonRoot(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            var hasObject = false;
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                hasObject = true;
            }
            return hasObject;
        }

        return false;
    }

    internal static string FormatResetTime(string raw, DateTimeOffset? nowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            var now = nowOverride ?? DateTimeOffset.UtcNow;
            var diff = dto.ToUniversalTime() - now.ToUniversalTime();
            if (diff <= TimeSpan.FromMinutes(1)) return string.Empty;
            if (diff.TotalDays >= 1)
            {
                var days = (int)diff.TotalDays;
                var hours = diff.Hours;
                return hours > 0 ? $"Resets in {days}d {hours}h" : $"Resets in {days}d";
            }
            if (diff.TotalHours >= 1)
            {
                var hours = (int)diff.TotalHours;
                var mins = diff.Minutes;
                return mins > 0 ? $"Resets in {hours}h {mins}m" : $"Resets in {hours}h";
            }
            return $"Resets in {Math.Max(1, (int)Math.Ceiling(diff.TotalMinutes))}m";
        }
        return raw.StartsWith("Reset", StringComparison.OrdinalIgnoreCase) ? raw : $"Resets in {raw}";
    }

    private static string FormatPlanName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Antigravity CLI";
        if (raw.Contains("Google AI", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            return raw.Trim();
        }
        return $"Antigravity {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(raw.Replace('_', ' ').Replace('-', ' '))}";
    }

    private static bool TryGetString(JsonElement el, out string value, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
            {
                value = p.GetString()!.Trim();
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetDouble(JsonElement el, out double value, params string[] keys)
        => TryGetDoubleWithKey(el, out value, out _, keys);

    private static bool TryGetDoubleWithKey(JsonElement el, out double value, out string matchedKey, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value))
                {
                    matchedKey = k;
                    return true;
                }
                if (p.ValueKind == JsonValueKind.String &&
                    double.TryParse(p.GetString()?.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                {
                    matchedKey = k;
                    return true;
                }
            }
        }
        value = 0;
        matchedKey = string.Empty;
        return false;
    }

    [GeneratedRegex(@"(?i)(\d+(?:\.\d+)?)\s*%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"(?i)(resets?\s+(?:in\s+)?[^\r\n|]+)$")]
    private static partial Regex ResetRegex();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();
}
