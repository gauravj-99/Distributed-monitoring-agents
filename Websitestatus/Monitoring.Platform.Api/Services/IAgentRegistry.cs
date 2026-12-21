using Monitoring.Platform.Api.Models;

namespace Monitoring.Platform.Api.Services;

/// <summary>Defines enrollment and agent registration persistence operations.</summary>
public interface IAgentRegistry
{
    /// <summary>Creates the registry schema if it does not yet exist.</summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Creates a single-use token and returns it once to the provisioning operator.</summary>
    Task<string> IssueEnrollmentTokenAsync(TimeSpan lifetime, CancellationToken cancellationToken);

    /// <summary>Authenticates and creates or updates an agent registration.</summary>
    Task<RegisterAgentResponse?> RegisterAsync(
        RegisterAgentRequest request, string bearerToken, CancellationToken cancellationToken);

    /// <summary>Gets the telemetry signing key for a registered server.</summary>
    Task<string?> GetTelemetrySigningKeyAsync(string serverId, CancellationToken cancellationToken);
}
