namespace KryonDesk.Core.Connectors;

// Validasi segmen dan path URL REST API connector untuk mencegah dot-segment path traversal (.., .) dan parameter smuggling
internal static class ConnectorPathValidator
{
    public static string ValidateAndEncodeSegment(string? value, string paramName)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException($"Missing required parameter '{paramName}'.", paramName);
        }

        if (ContainsInvalidSegmentChars(trimmed, disallowColon: false))
        {
            throw new ArgumentException($"Invalid path segment for '{paramName}': '{trimmed}'.", paramName);
        }

        return Uri.EscapeDataString(trimmed);
    }

    public static string ValidateAndEncodePath(
        string? rawPath,
        string paramName,
        bool allowEmpty = false,
        bool disallowColon = false)
    {
        var trimmed = (rawPath ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            if (allowEmpty) return string.Empty;
            throw new ArgumentException($"Missing required parameter '{paramName}'.", paramName);
        }

        if (trimmed.Contains('\\') || trimmed.Contains('?') || trimmed.Contains('#'))
        {
            throw new ArgumentException($"Invalid characters in '{paramName}': '{rawPath}'.", paramName);
        }

        foreach (var ch in trimmed)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                throw new ArgumentException($"Control characters are not allowed in '{paramName}'.", paramName);
            }
        }

        var rawSegments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            if (allowEmpty) return string.Empty;
            throw new ArgumentException($"Missing required parameter '{paramName}'.", paramName);
        }

        var encodedSegments = new List<string>(rawSegments.Length);
        foreach (var seg in rawSegments)
        {
            if (ContainsInvalidSegmentChars(seg, disallowColon))
            {
                throw new ArgumentException($"Path traversal or invalid segment detected in '{paramName}': '{seg}'.", paramName);
            }
            encodedSegments.Add(Uri.EscapeDataString(seg));
        }

        return string.Join('/', encodedSegments);
    }

    private static bool ContainsInvalidSegmentChars(string segment, bool disallowColon)
    {
        if (segment is "." or "..") return true;
        if (segment.Contains('/') || segment.Contains('\\') || segment.Contains('?') || segment.Contains('#'))
        {
            return true;
        }
        if (disallowColon && segment.Contains(':'))
        {
            return true;
        }

        foreach (var ch in segment)
        {
            if (ch < 0x20 || ch == 0x7F) return true;
        }

        // Cek juga bentuk percent-encoded agar %2e%2e atau %2f tidak bisa menyelundupkan traversal
        try
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or "..") return true;
            if (decoded.Contains('/') || decoded.Contains('\\')) return true;
            if (disallowColon && decoded.Contains(':')) return true;
        }
        catch
        {
            return true;
        }

        return false;
    }
}
