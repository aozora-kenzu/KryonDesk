using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Connectors;

public sealed record ConnectorTestResult(bool Success, string AccountLabel, string Message);

public sealed record ConnectorExecutionResult(bool IsError, string Output);

public interface IConnectorProvider
{
    ConnectorKind Kind { get; }
    string DefaultId { get; }
    string Name { get; }
    string Handle { get; }
    string Description { get; }
    string MarketplaceGroup { get; }
    string IconName { get; }
    ConnectorAuthKind AuthKind { get; }
    IReadOnlyList<ConnectorActionDefinition> Actions { get; }

    Task<ConnectorTestResult> TestConnectionAsync(
        ConnectorConfig config,
        CancellationToken cancellationToken = default);

    Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default);
}
