namespace Reelay.Client;

/// <summary>One entry of <c>GET /api/integrations/health</c>. Not in Reelay.Contracts (yet).</summary>
public sealed record IntegrationStatusDto(string Name, bool Configured, bool Reachable, string? Detail);
