using System.Security.Cryptography;
using System.Text;

namespace KryonDesk.Core.Security;

// Penyimpanan rahasia lokal menggunakan Windows DPAPI (CurrentUser) tanpa registry atau AppData
public static class DpapiSecretStore
{
    public const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("KryonDesk.Portable.Secret.v1");

    public static string Encrypt(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        if (plainText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return plainText;
        }

        var raw = Encoding.UTF8.GetBytes(plainText);
        var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(encrypted);
    }

    public static string Decrypt(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
        {
            return string.Empty;
        }

        if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return storedValue;
        }

        try
        {
            var payload = Convert.FromBase64String(storedValue[Prefix.Length..]);
            var decrypted = ProtectedData.Unprotect(payload, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch (CryptographicException)
        {
            return string.Empty;
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    public static string Mask(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return string.Empty;
        }

        if (plainText.Length <= 8)
        {
            return new string('*', plainText.Length);
        }

        return $"{plainText[..4]}...{plainText[^4..]}";
    }
}
