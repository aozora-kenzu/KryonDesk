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

        // Hanya lewati enkripsi bila string benar-benar ciphertext DPAPI valid,
        // agar secret plaintext yang kebetulan diawali "dpapi:" tetap terenkripsi.
        if (plainText.StartsWith(Prefix, StringComparison.Ordinal) && TryDecrypt(plainText, out _))
        {
            return plainText;
        }

        var raw = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    // Mencoba mendekripsi nilai DPAPI; mengembalikan false (plainText = "") saat payload rusak/beda akun Windows
    public static bool TryDecrypt(string? storedValue, out string plainText)
    {
        if (string.IsNullOrEmpty(storedValue))
        {
            plainText = string.Empty;
            return true;
        }

        if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            plainText = storedValue;
            return true;
        }

        byte[]? decrypted = null;
        try
        {
            var payload = Convert.FromBase64String(storedValue[Prefix.Length..]);
            decrypted = ProtectedData.Unprotect(payload, Entropy, DataProtectionScope.CurrentUser);
            plainText = Encoding.UTF8.GetString(decrypted);
            return true;
        }
        catch (CryptographicException)
        {
            plainText = string.Empty;
            return false;
        }
        catch (FormatException)
        {
            plainText = string.Empty;
            return false;
        }
        finally
        {
            if (decrypted is not null)
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }
        }
    }

    public static string Decrypt(string? storedValue)
        => TryDecrypt(storedValue, out var plainText) ? plainText : string.Empty;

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
