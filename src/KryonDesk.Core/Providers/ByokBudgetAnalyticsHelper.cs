using System.Globalization;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

public enum ByokBudgetStatus
{
    Disabled,
    Normal,
    Warning,
    Exceeded
}

public sealed record ProjectCostBreakdown(
    string ProjectId,
    string ProjectName,
    long Requests,
    long TotalTokens,
    double TotalCostUsd,
    double CurrentMonthCostUsd,
    double ShareRatio);

public sealed record ByokBudgetEvaluation(
    string CurrentMonthKey,
    double CurrentMonthCostUsd,
    double MonthlyBudgetUsd,
    int AlertThresholdPercent,
    double UsagePercent,
    double ProgressRatio,
    ByokBudgetStatus Status,
    string HeadlineText,
    string DetailText);

public sealed record ByokAnalyticsSnapshot(
    IReadOnlyList<ProjectCostBreakdown> Projects,
    ByokBudgetEvaluation Budget);

// Helper analitik biaya BYOK per project serta evaluasi ambang batas anggaran bulanan
public static class ByokBudgetAnalyticsHelper
{
    public const string UnassignedProjectId = "__unassigned__";
    public const string UnassignedProjectName = "Unassigned / General";

    public static string GetMonthKey(DateTimeOffset timestampUtc)
        => timestampUtc.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static ByokAnalyticsSnapshot ComputeAnalytics(
        UsageSummary usage,
        IEnumerable<ConversationRecord> conversations,
        IEnumerable<ProjectItem> projects,
        IEnumerable<ProviderConfig> providers,
        double monthlyBudgetUsd,
        int alertThresholdPercent,
        DateTimeOffset? nowUtc = null,
        string? currencyCode = null,
        IReadOnlyDictionary<string, double>? exchangeRates = null)
    {
        var effectiveNow = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var currentMonthKey = GetMonthKey(effectiveNow);
        var clampedThreshold = Math.Clamp(alertThresholdPercent, 10, 100);
        var cleanBudget = (double.IsNaN(monthlyBudgetUsd) || double.IsInfinity(monthlyBudgetUsd) || monthlyBudgetUsd < 0)
            ? 0.0
            : monthlyBudgetUsd;

        var projectNames = projects
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.IsNullOrWhiteSpace(g.First().Name) ? g.Key : g.First().Name.Trim(), StringComparer.OrdinalIgnoreCase);

        var providerList = providers.ToList();
        var accountBasedIds = new HashSet<string>(
            providerList.Where(p => p.IsAccountBased).Select(p => p.Id),
            StringComparer.OrdinalIgnoreCase);

        bool IsAccountBased(string? providerId, string? providerName)
        {
            if (!string.IsNullOrWhiteSpace(providerId) && accountBasedIds.Contains(providerId))
            {
                return true;
            }

            var pid = providerId ?? string.Empty;
            var pname = providerName ?? string.Empty;
            return pid.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                   || pid.Contains("copilot", StringComparison.OrdinalIgnoreCase)
                   || pid.Contains("github-models", StringComparison.OrdinalIgnoreCase)
                   || pname.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)
                   || pname.Contains("GitHub Copilot", StringComparison.OrdinalIgnoreCase);
        }

        var buckets = new Dictionary<string, (string Name, long Requests, long Tokens, double TotalCost, double MonthCost)>(StringComparer.OrdinalIgnoreCase);

        void Accumulate(string? rawProjectId, string? fallbackName, string monthKey, long requests, long tokens, double cost)
        {
            var pid = string.IsNullOrWhiteSpace(rawProjectId) ? UnassignedProjectId : rawProjectId.Trim();
            var resolvedName = pid.Equals(UnassignedProjectId, StringComparison.OrdinalIgnoreCase)
                ? UnassignedProjectName
                : projectNames.TryGetValue(pid, out var knownName)
                    ? knownName
                    : (!string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : pid);

            if (!buckets.TryGetValue(pid, out var cur))
            {
                cur = (resolvedName, 0, 0, 0, 0);
            }

            var monthAdd = string.Equals(monthKey, currentMonthKey, StringComparison.Ordinal) ? cost : 0.0;
            buckets[pid] = (
                resolvedName,
                cur.Requests + requests,
                cur.Tokens + tokens,
                cur.TotalCost + cost,
                cur.MonthCost + monthAdd);
        }

        if (usage.ProjectEntries.Count > 0)
        {
            foreach (var entry in usage.ProjectEntries)
            {
                Accumulate(entry.ProjectId, entry.ProjectName, entry.MonthKey, entry.Requests, entry.TotalTokens, entry.EstimatedCostUsd);
            }
        }
        else
        {
            // Backfill otomatis dari riwayat percakapan BYOK untuk pengguna yang baru upgrade versi
            foreach (var conv in conversations)
            {
                if (IsAccountBased(conv.ProviderId, null))
                {
                    continue;
                }

                foreach (var msg in conv.Messages)
                {
                    if (msg.Usage is not { TotalTokens: > 0 } msgUsage)
                    {
                        continue;
                    }
                    if (IsAccountBased(conv.ProviderId, msg.ProviderName))
                    {
                        continue;
                    }

                    var msgMonth = GetMonthKey(msg.Timestamp);
                    Accumulate(conv.ProjectId, null, msgMonth, 1, msgUsage.TotalTokens, msgUsage.EstimatedCostUsd);
                }
            }
        }

        var maxCost = buckets.Values.Select(b => b.TotalCost).DefaultIfEmpty(0.0).Max();
        var maxTokens = Math.Max(1L, buckets.Values.Select(b => b.Tokens).DefaultIfEmpty(0L).Max());

        var breakdowns = buckets
            .OrderByDescending(kv => kv.Value.TotalCost)
            .ThenByDescending(kv => kv.Value.Tokens)
            .Select(kv =>
            {
                var share = maxCost > 0
                    ? Math.Clamp(kv.Value.TotalCost / maxCost, 0.03, 1.0)
                    : (kv.Value.Tokens > 0 ? Math.Clamp((double)kv.Value.Tokens / maxTokens, 0.03, 1.0) : 0.0);

                return new ProjectCostBreakdown(
                    kv.Key,
                    kv.Value.Name,
                    kv.Value.Requests,
                    kv.Value.Tokens,
                    kv.Value.TotalCost,
                    kv.Value.MonthCost,
                    share);
            })
            .ToList();

        var currentMonthCost = buckets.Values.Sum(b => b.MonthCost);
        var budgetEval = EvaluateBudget(currentMonthKey, currentMonthCost, cleanBudget, clampedThreshold, currencyCode, exchangeRates);
        return new ByokAnalyticsSnapshot(breakdowns, budgetEval);
    }

    private static ByokBudgetEvaluation EvaluateBudget(
        string monthKey,
        double currentMonthCostUsd,
        double monthlyBudgetUsd,
        int alertThresholdPercent,
        string? currencyCode,
        IReadOnlyDictionary<string, double>? exchangeRates)
    {
        if (monthlyBudgetUsd <= 0)
        {
            var zeroSpendText = CurrencyCatalog.FormatCost(currentMonthCostUsd, currencyCode, exchangeRates);
            return new ByokBudgetEvaluation(
                monthKey,
                currentMonthCostUsd,
                0,
                alertThresholdPercent,
                0,
                0,
                ByokBudgetStatus.Disabled,
                "Disabled",
                $"{zeroSpendText} spent in {monthKey} · Set a monthly limit to enable alerts.");
        }

        var percent = (currentMonthCostUsd / monthlyBudgetUsd) * 100.0;
        var ratio = Math.Clamp(currentMonthCostUsd / monthlyBudgetUsd, 0.0, 1.0);
        var spendText = CurrencyCatalog.FormatCost(currentMonthCostUsd, currencyCode, exchangeRates);
        var limitText = CurrencyCatalog.FormatCost(monthlyBudgetUsd, currencyCode, exchangeRates, compactBudget: true);
        var pctText = percent.ToString("0.0", CultureInfo.InvariantCulture);

        if (currentMonthCostUsd >= monthlyBudgetUsd)
        {
            return new ByokBudgetEvaluation(
                monthKey,
                currentMonthCostUsd,
                monthlyBudgetUsd,
                alertThresholdPercent,
                percent,
                ratio,
                ByokBudgetStatus.Exceeded,
                "Budget Exceeded",
                $"BYOK spend {spendText} has exceeded your {limitText} monthly budget ({pctText}%).");
        }

        if (percent >= alertThresholdPercent)
        {
            return new ByokBudgetEvaluation(
                monthKey,
                currentMonthCostUsd,
                monthlyBudgetUsd,
                alertThresholdPercent,
                percent,
                ratio,
                ByokBudgetStatus.Warning,
                "Near Limit",
                $"BYOK spend {spendText} reached {pctText}% of your {limitText} monthly budget (alert at {alertThresholdPercent}%).");
        }

        return new ByokBudgetEvaluation(
            monthKey,
            currentMonthCostUsd,
            monthlyBudgetUsd,
            alertThresholdPercent,
            percent,
            ratio,
            ByokBudgetStatus.Normal,
            "Within Budget",
            $"{spendText} / {limitText} used in {monthKey} ({pctText}%).");
    }
}
