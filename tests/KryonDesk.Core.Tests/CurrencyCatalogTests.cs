using System.Net;
using System.Text;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class CurrencyCatalogTests
{
    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public void BuiltInCurrencies_ContainsMajorCurrenciesIncludingIndonesia()
    {
        var codes = CurrencyCatalog.BuiltInCurrencies.Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] required = ["USD", "IDR", "EUR", "GBP", "JPY", "SGD", "MYR", "AUD", "CAD", "CHF", "CNY", "KRW", "INR", "SAR"];
        foreach (var code in required)
        {
            Assert.Contains(code, codes);
        }
    }

    [Fact]
    public void ConvertAndFormatCost_HandlesDefaultAndCustomRates()
    {
        var custom = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDR"] = 16_000.0,
            ["EUR"] = 0.90
        };

        Assert.Equal(160_000.0, CurrencyCatalog.ConvertFromUsd(10.0, "IDR", custom), 4);
        Assert.Equal(10.0, CurrencyCatalog.ConvertToUsd(160_000.0, "IDR", custom), 4);
        Assert.Equal("Rp 160,000", CurrencyCatalog.FormatCost(10.0, "IDR", custom, compactBudget: true));
        Assert.Equal("Rp 16.00", CurrencyCatalog.FormatCost(0.001, "IDR", custom));
        Assert.Equal("$0.0125", CurrencyCatalog.FormatCost(0.0125, "USD", custom));
        Assert.Equal("€9.00", CurrencyCatalog.FormatCost(10.0, "EUR", custom, compactBudget: true));
        Assert.Equal("160000", CurrencyCatalog.FormatEditableBudgetInput(10.0, "IDR", custom));
        Assert.Equal("10", CurrencyCatalog.FormatEditableBudgetInput(10.0, "USD", custom));
    }

    [Fact]
    public void ByokBudgetAnalyticsHelper_FormatsBudgetInSelectedCurrency()
    {
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var usage = new UsageSummary
        {
            ProjectEntries =
            [
                new ProjectUsageEntry
                {
                    ProjectId = "p1",
                    ProjectName = "KryonDesk",
                    MonthKey = "2026-12",
                    Requests = 3,
                    InputTokens = 1000,
                    EstimatedCostUsd = 5.0
                }
            ]
        };

        var snap = ByokBudgetAnalyticsHelper.ComputeAnalytics(
            usage,
            [],
            [],
            [],
            monthlyBudgetUsd: 10.0,
            alertThresholdPercent: 80,
            nowUtc: now,
            currencyCode: "IDR",
            exchangeRates: new Dictionary<string, double> { ["IDR"] = 16_000.0 });

        Assert.Contains("Rp 80,000", snap.Budget.DetailText);
        Assert.Contains("Rp 160,000", snap.Budget.DetailText);
    }

    [Fact]
    public async Task FetchLiveRatesAsync_ParsesKnownCurrencies()
    {
        const string sample = """{"result":"success","rates":{"USD":1,"IDR":16123.45,"EUR":0.91,"JPY":154.2,"XYZ":999}}""";
        using var http = new HttpClient(new StubHandler(sample));

        var rates = await CurrencyCatalog.FetchLiveRatesAsync(http);

        Assert.Equal(1.0, rates["USD"]);
        Assert.Equal(16123.45, rates["IDR"], 2);
        Assert.Equal(0.91, rates["EUR"], 2);
        Assert.Equal(154.2, rates["JPY"], 2);
        Assert.False(rates.ContainsKey("XYZ"));
    }
}
