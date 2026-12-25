using System.Globalization;
using System.Text.Json;

namespace KryonDesk.Core.Providers;

// Definisi mata uang tampilan untuk estimasi biaya penggunaan token & anggaran bulanan BYOK
public sealed record CurrencyDefinition(
    string Code,
    string Name,
    string Country,
    string Symbol,
    double DefaultRatePerUsd,
    bool IsZeroDecimalUnit);

// Katalog mata uang utama (termasuk IDR / Indonesia) beserta helper konversi, format, dan sinkronisasi kurs live
public static class CurrencyCatalog
{
    public const string DefaultCurrencyCode = "USD";
    public const string LiveRatesEndpoint = "https://open.er-api.com/v6/latest/USD";

    public static IReadOnlyList<CurrencyDefinition> BuiltInCurrencies { get; } =
    [
        new("USD", "US Dollar", "United States", "$", 1.0, false),
        new("IDR", "Indonesian Rupiah", "Indonesia", "Rp ", 16_300.0, true),
        new("EUR", "Euro", "Eurozone", "€", 0.92, false),
        new("GBP", "British Pound", "United Kingdom", "£", 0.79, false),
        new("JPY", "Japanese Yen", "Japan", "¥", 155.0, true),
        new("SGD", "Singapore Dollar", "Singapore", "S$", 1.34, false),
        new("MYR", "Malaysian Ringgit", "Malaysia", "RM ", 4.45, false),
        new("AUD", "Australian Dollar", "Australia", "A$", 1.54, false),
        new("CAD", "Canadian Dollar", "Canada", "C$", 1.39, false),
        new("CHF", "Swiss Franc", "Switzerland", "CHF ", 0.88, false),
        new("CNY", "Chinese Yuan", "China", "CN¥", 7.25, false),
        new("KRW", "South Korean Won", "South Korea", "₩", 1_430.0, true),
        new("INR", "Indian Rupee", "India", "₹", 85.0, false),
        new("SAR", "Saudi Riyal", "Saudi Arabia", "SAR ", 3.75, false)
    ];

    public static CurrencyDefinition Resolve(string? code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            var trimmed = code.Trim();
            foreach (var c in BuiltInCurrencies)
            {
                if (c.Code.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }
        }

        return BuiltInCurrencies[0];
    }

    public static string NormalizeCode(string? code) => Resolve(code).Code;

    public static double GetRatePerUsd(string? code, IReadOnlyDictionary<string, double>? customRates = null)
    {
        var def = Resolve(code);
        if (def.Code.Equals(DefaultCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        if (customRates is not null &&
            customRates.TryGetValue(def.Code, out var rate) &&
            !double.IsNaN(rate) &&
            !double.IsInfinity(rate) &&
            rate > 0)
        {
            return rate;
        }

        return def.DefaultRatePerUsd;
    }

    public static double ConvertFromUsd(
        double usdAmount,
        string? code,
        IReadOnlyDictionary<string, double>? customRates = null)
    {
        if (double.IsNaN(usdAmount) || double.IsInfinity(usdAmount))
        {
            return 0.0;
        }

        return usdAmount * GetRatePerUsd(code, customRates);
    }

    public static double ConvertToUsd(
        double localAmount,
        string? code,
        IReadOnlyDictionary<string, double>? customRates = null)
    {
        if (double.IsNaN(localAmount) || double.IsInfinity(localAmount))
        {
            return 0.0;
        }

        var rate = GetRatePerUsd(code, customRates);
        return rate > 0 ? localAmount / rate : localAmount;
    }

    public static string FormatCost(
        double usdAmount,
        string? code,
        IReadOnlyDictionary<string, double>? customRates = null,
        bool compactBudget = false)
    {
        var def = Resolve(code);
        var converted = ConvertFromUsd(usdAmount, def.Code, customRates);
        var sign = converted < 0 ? "-" : string.Empty;
        var abs = Math.Abs(converted);

        if (def.IsZeroDecimalUnit)
        {
            if (abs == 0)
            {
                return $"{def.Symbol}0";
            }

            if (compactBudget || abs >= 100.0)
            {
                return $"{sign}{def.Symbol}{abs.ToString("N0", CultureInfo.InvariantCulture)}";
            }

            return $"{sign}{def.Symbol}{abs.ToString("0.00", CultureInfo.InvariantCulture)}";
        }

        var fmt = compactBudget ? "N2" : "0.0000";
        return $"{sign}{def.Symbol}{abs.ToString(fmt, CultureInfo.InvariantCulture)}";
    }

    public static string FormatEditableBudgetInput(
        double usdBudget,
        string? code,
        IReadOnlyDictionary<string, double>? customRates = null)
    {
        if (usdBudget <= 0 || double.IsNaN(usdBudget) || double.IsInfinity(usdBudget))
        {
            return string.Empty;
        }

        var def = Resolve(code);
        var local = ConvertFromUsd(usdBudget, def.Code, customRates);
        return def.IsZeroDecimalUnit
            ? Math.Round(local, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
            : Math.Round(local, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
    }

    // Mengambil kurs referensi terbaru terhadap USD dari API publik bebas-key (open.er-api.com)
    public static async Task<Dictionary<string, double>> FetchLiveRatesAsync(
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var response = await httpClient.GetAsync(LiveRatesEndpoint, timeoutCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("rates", out var ratesElem) || ratesElem.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Currency API response did not contain a valid 'rates' object.");
        }

        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [DefaultCurrencyCode] = 1.0
        };

        foreach (var def in BuiltInCurrencies)
        {
            if (def.Code.Equals(DefaultCurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ratesElem.TryGetProperty(def.Code, out var rateElem) &&
                rateElem.TryGetDouble(out var rate) &&
                !double.IsNaN(rate) &&
                !double.IsInfinity(rate) &&
                rate > 0)
            {
                result[def.Code] = rate;
            }
        }

        return result;
    }
}
