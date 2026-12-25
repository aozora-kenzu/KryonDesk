using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorActionPermission
{
    Allow,
    Ask,
    Off
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorGroupPermission
{
    Allow,
    Ask,
    Off,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorActionCategory
{
    Read,
    WriteDelete
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorAuthKind
{
    None,
    ApiToken,
    OAuthPkce
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorKind
{
    GitHub,
    Cloudflare,
    Gmail,
    GoogleDrive,
    GoogleDocs,
    GoogleSheets,
    OneDrive,
    CustomMcp
}

public sealed class ConnectorActionDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public ConnectorActionCategory Category { get; set; } = ConnectorActionCategory.WriteDelete;
    public string InputSchemaJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
}

// Konfigurasi portable untuk Built-in Connector di data/connectors.json (kredensial terenkripsi Windows DPAPI)
public sealed class ConnectorConfig
{
    public string Id { get; set; } = string.Empty;
    public ConnectorKind Kind { get; set; } = ConnectorKind.GitHub;
    public string Name { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string MarketplaceGroup { get; set; } = "Developer";
    public string IconName { get; set; } = "plug";
    public ConnectorAuthKind AuthKind { get; set; } = ConnectorAuthKind.ApiToken;

    public bool IsInstalled { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsConnected { get; set; }
    public string ConnectedAccountLabel { get; set; } = string.Empty;
    public string LastStatus { get; set; } = "Not connected";

    // Nilai terenkripsi DPAPI (mis. "token", "client_id", "client_secret", "access_token", "refresh_token")
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> EncryptedSecrets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Pengaturan non-rahasia (mis. "account_id", "default_owner", "token_expires_utc", "redirect_port")
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Kebijakan izin independen dari mode Composer (Request Review / Auto / Turbo)
    public ConnectorActionPermission ReadGroupDefault { get; set; } = ConnectorActionPermission.Allow;
    public ConnectorActionPermission WriteDeleteGroupDefault { get; set; } = ConnectorActionPermission.Ask;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ConnectorActionPermission> ActionOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool HasAnySecret => EncryptedSecrets.Values.Any(v => !string.IsNullOrWhiteSpace(v));
}
