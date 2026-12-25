using KryonDesk.Core.Providers;

namespace KryonDesk.App.Services;

// Pengelola state mata uang aktif di sisi UI agar seluruh label estimasi biaya tampil konsisten
public static class AppCurrencyManager
{
    private static readonly Lock SyncLock = new();
    private static string _currentCode = CurrencyCatalog.DefaultCurrencyCode;
    private static Dictionary<string, double> _currentRates = new(StringComparer.OrdinalIgnoreCase);

    public static string CurrentCode
    {
        get
        {
            lock (SyncLock)
            {
                return _currentCode;
            }
        }
    }

    public static void Apply(string? currencyCode, IReadOnlyDictionary<string, double>? rates = null)
    {
        var normalized = CurrencyCatalog.NormalizeCode(currencyCode);
        var copy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (rates is not null)
        {
            foreach (var (k, v) in rates)
            {
                if (!string.IsNullOrWhiteSpace(k) && !double.IsNaN(v) && !double.IsInfinity(v) && v > 0)
                {
                    copy[k] = v;
                }
            }
        }

        lock (SyncLock)
        {
            _currentCode = normalized;
            _currentRates = copy;
        }
    }

    public static string Format(double usdAmount, bool compactBudget = false)
    {
        string code;
        Dictionary<string, double> rates;
        lock (SyncLock)
        {
            code = _currentCode;
            rates = _currentRates;
        }

        return CurrencyCatalog.FormatCost(usdAmount, code, rates, compactBudget);
    }
}
