using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpTransport
{
    Stdio,
    Http
}

// Konfigurasi plugin MCP / Custom Tool server
public sealed class McpPluginConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public McpTransport Transport { get; set; } = McpTransport.Stdio;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string EndpointUrl { get; set; } = string.Empty;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; set; }
    public List<McpToolDefinition> DiscoveredTools { get; set; } = [];
    public string LastStatus { get; set; } = "Not tested";

    // Kebijakan izin granular independen dari Composer (sama dengan Built-in Connectors)
    public ConnectorActionPermission ReadGroupDefault { get; set; } = ConnectorActionPermission.Allow;
    public ConnectorActionPermission WriteDeleteGroupDefault { get; set; } = ConnectorActionPermission.Ask;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ConnectorActionPermission> ActionOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class McpToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InputSchemaJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
    public bool? ReadOnlyHint { get; set; }
    public bool? DestructiveHint { get; set; }
}
