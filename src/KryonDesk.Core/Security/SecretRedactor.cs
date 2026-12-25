using System.Text.Json;
using System.Text.RegularExpressions;

namespace KryonDesk.Core.Security;

// Redaksi otomatis API key, GitHub PAT, token OAuth, JWT, dan secret yang terdaftar sebelum ditulis ke log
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
        GoogleOAuthTokenRegex(),
        JwtRegex(),
        BearerHeaderRegex(),
        ApiKeyHeaderRegex(),
        BareBearerRegex(),
        SecretParamRegex()
    ];

    public void RegisterSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < 8)
        {
            return;
        }

        lock (_lock)
        {
            AddSecretVariants(_registeredSecrets, secret);
        }
    }

    // Ganti seluruh daftar secret terdaftar secara atomik dalam satu lock tanpa celah TOCTOU
    public void ReplaceRegistered(IEnumerable<string> secrets)
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        if (secrets is not null)
        {
            foreach (var secret in secrets)
            {
                AddSecretVariants(next, secret);
            }
        }

        lock (_lock)
        {
            _registeredSecrets.Clear();
            foreach (var item in next)
            {
                _registeredSecrets.Add(item);
            }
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
            result = regex.Replace(result, static match =>
            {
                var secretGroup = match.Groups["secret"];
                if (secretGroup.Success)
                {
                    var relIndex = secretGroup.Index - match.Index;
                    return string.Concat(
                        match.Value.AsSpan(0, relIndex),
                        Replacement,
                        match.Value.AsSpan(relIndex + secretGroup.Length));
                }
                return Replacement;
            });
        }

        return result;
    }

    private static void AddSecretVariants(HashSet<string> target, string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return;
        }

        var trimmed = secret.Trim();
        if (trimmed.Length < 8)
        {
            return;
        }

        target.Add(trimmed);

        // Daftarkan juga varian URL-encoded dan JSON-escaped agar secret di query string atau payload JSON ikut teredaksi
        var urlEncoded = Uri.EscapeDataString(trimmed);
        if (urlEncoded.Length >= 8 && !string.Equals(urlEncoded, trimmed, StringComparison.Ordinal))
        {
            target.Add(urlEncoded);
        }

        var jsonEncoded = JsonEncodedText.Encode(trimmed).ToString();
        if (jsonEncoded.Length >= 8 && !string.Equals(jsonEncoded, trimmed, StringComparison.Ordinal))
        {
            target.Add(jsonEncoded);
        }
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

    [GeneratedRegex(@"(?<![A-Za-z0-9\-_])ya29\.[A-Za-z0-9\-_.]{20,}")]
    private static partial Regex GoogleOAuthTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9\-_])eyJ[A-Za-z0-9\-_]{10,}\.eyJ[A-Za-z0-9\-_]{10,}\.[A-Za-z0-9\-_]{10,}")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)(Authorization\s*:\s*Bearer\s+)(?<secret>[^\s""',;}\[\]\r\n]{12,})")]
    private static partial Regex BearerHeaderRegex();

    [GeneratedRegex(@"(?i)((?:x-api-key|x-goog-api-key)\s*[:=]\s*[""']?)(?<secret>[^\s""',;}\[\]\r\n]{8,})")]
    private static partial Regex ApiKeyHeaderRegex();

    [GeneratedRegex(@"(?i)(\bBearer\s+)(?<secret>[^\s""',;}\[\]\r\n]{12,})")]
    private static partial Regex BareBearerRegex();

    [GeneratedRegex(@"(?i)([""']?(?:access_token|refresh_token|client_secret|api_key)[""']?\s*[:=]\s*[""']?)(?<secret>[^\s""'&,;}\[\]\r\n]{8,})")]
    private static partial Regex SecretParamRegex();
}
