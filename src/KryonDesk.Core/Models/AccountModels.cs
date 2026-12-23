using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

// Profil satu akun Google Antigravity CLI yang diisolasi ke data/accounts/agy/<Id>/.gemini/
public sealed class AgyAccountProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "Account 1";
    public string Email { get; set; } = string.Empty;
    public string PlanLabel { get; set; } = "Antigravity CLI";
    public bool IsAuthenticated { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }

    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Email)
        ? Email
        : (string.IsNullOrWhiteSpace(Label) ? Id : Label);
}

// Profil satu akun GitHub Copilot (Fine-Grained PAT terenkripsi DPAPI)
public sealed class CopilotAccountProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "Primary GitHub";
    public string AccountLogin { get; set; } = string.Empty;
    public string PlanLabel { get; set; } = "GitHub Copilot";
    public string EncryptedPat { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }

    [JsonIgnore]
    public bool HasPat => !string.IsNullOrWhiteSpace(EncryptedPat);

    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(AccountLogin)
        ? $"@{AccountLogin}"
        : (string.IsNullOrWhiteSpace(Label) ? Id : Label);
}

// Penyimpanan multi-akun untuk Antigravity CLI dan GitHub Copilot (pemilihan akun 100% manual tanpa auto-rotasi)
public sealed class CliAccountsStoreData
{
    public string? ActiveAgyAccountId { get; set; }
    public string? ActiveCopilotAccountId { get; set; }
    public List<AgyAccountProfile> AgyAccounts { get; set; } = [];
    public List<CopilotAccountProfile> CopilotAccounts { get; set; } = [];

    public AgyAccountProfile? GetActiveAgyAccount()
    {
        if (AgyAccounts.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(ActiveAgyAccountId))
        {
            var match = AgyAccounts.FirstOrDefault(a => a.Id.Equals(ActiveAgyAccountId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return AgyAccounts[0];
    }

    public CopilotAccountProfile? GetActiveCopilotAccount()
    {
        if (CopilotAccounts.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(ActiveCopilotAccountId))
        {
            var match = CopilotAccounts.FirstOrDefault(a => a.Id.Equals(ActiveCopilotAccountId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return CopilotAccounts[0];
    }
}
