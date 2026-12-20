using System.Text.RegularExpressions;

namespace KryonDesk.Core.Security;

// Redaksi otomatis API key, GitHub PAT, dan secret yang terdaftar sebelum ditulis ke log
public sealed partial class SecretRedactor
{
    public const string Replacement = "[REDACTED]";
    private readonly Lock _lock = new();
    private readonly HashSet<string> _registeredSecrets = new(StringComparer.Ordinal);

    private static readonly Regex[] SecretPatterns =
    [
        OpenAiOrAntRegex(),
        OpenRouterRegex(),
        GitHubClassicRegex(),
        GitHubFineGrainedRegex(),
        GeminiKeyRegex(),
        BearerHeaderRegex()
    ];

    public void RegisterSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < 8)
        {
            return;
        }

        lock (_lock)
        {
            _registeredSecrets.Add(secret.Trim());
        }
    }

    public void ClearRegistered()
    {
        lock (_lock)
        {
            _registeredSecrets.Clear();
        }
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;

        string[] snapshot;
        lock (_lock)
        {
            snapshot = _registeredSecrets.Count == 0 ? [] : [.. _registeredSecrets.OrderByDescending(s => s.Length)];
        }

        foreach (var secret in snapshot)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, Replacement, StringComparison.Ordinal);
            }
        }

        foreach (var regex in SecretPatterns)
        {
            result = regex.Replace(result, match =>
            {
                if (match.Groups.Count > 1 && match.Groups["secret"].Success)
                {
                    return match.Value.Replace(match.Groups["secret"].Value, Replacement, StringComparison.Ordinal);
                }
                return Replacement;
            });
        }

        return result;
    }

    [GeneratedRegex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9\-_]{16,}\b")]
    private static partial Regex OpenAiOrAntRegex();

    [GeneratedRegex(@"\bsk-or-v1-[A-Za-z0-9]{16,}\b")]
    private static partial Regex OpenRouterRegex();

    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b")]
    private static partial Regex GitHubClassicRegex();

    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b")]
    private static partial Regex GitHubFineGrainedRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{25,}\b")]
    private static partial Regex GeminiKeyRegex();

    [GeneratedRegex(@"(?i)(Authorization\s*:\s*Bearer\s+)(?<secret>[^\s""',;}]{12,})")]
    private static partial Regex BearerHeaderRegex();
}
