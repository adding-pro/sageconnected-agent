using SageConnected.Relay.Agents;
using SageConnected.Relay.Data;
using SageConnected.Relay.Security;
using SageConnected.Relay.Tunnels;
using SageConnected.Relay.Updates;
using Tunnel.Protocol;

namespace SageConnected.Relay.Endpoints;

public sealed record CreateAgentRequest(string? DisplayName, int? Port, List<string>? AllowedSources);

public sealed record UpdateAgentRequest(string? DisplayName, List<string>? AllowedSources);

public sealed record CreateAgentResponse(
    string AgentId, int Port, string EnrollmentCode, string EnrollmentCodeWithHost, DateTimeOffset ExpiresAt, AgentView Agent);

public sealed record EnrollRequest(string? EnrollmentCode, string? MachineName);

public sealed record AgentStatusResponse(bool Online, DateTimeOffset? LastSeen, string? Version);

public sealed record ErrorResponse(string Error);

/// <summary>Definición de todas las rutas HTTP del relay, cada una en su zona.</summary>
internal static class RelayEndpoints
{
    public const string EnrollRateLimitPolicy = "enroll";

    public static void Map(WebApplication app, RelayOptions options)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

        MapAgentEndpoints(app);
        MapStatusEndpoints(app);
        MapAdminEndpoints(app, options);
    }

    private static void MapAgentEndpoints(WebApplication app)
    {
        app.Map(ProtocolConstants.ConnectPath, (HttpContext context, AgentConnectionHandler handler) => handler.HandleAsync(context))
            .InZone(RelayZone.Public);

        app.MapPost(ProtocolConstants.EnrollPath, async (EnrollRequest request, HttpContext context, AgentAdminService agents, RelayOptions options) =>
            {
                EnrollmentResult? result = await agents.EnrollAsync(request.EnrollmentCode, request.MachineName, ClientAddress.Get(context, options));
                return result is null
                    ? Results.BadRequest(new ErrorResponse("Código de alta no válido, caducado o ya utilizado."))
                    : Results.Ok(new { result.AgentId, result.AgentSecret, relayHost = result.RelayHost });
            })
            .InZone(RelayZone.Public)
            .RequireRateLimiting(EnrollRateLimitPolicy);

        app.MapGet(ProtocolConstants.UpdatePath, (UpdateManifestProvider updates) =>
                updates.GetCurrent() is { } manifest ? Results.Ok(manifest) : Results.NoContent())
            .InZone(RelayZone.Public);
    }

    private static void MapStatusEndpoints(WebApplication app)
    {
        // Estado para SageConnected: solo responde al origen autorizado de ese puerto (si no, 404),
        // así un cliente no puede consultar el estado del agente de otro.
        app.MapGet("/status/{port:int}", async (int port, HttpContext context, RelayStore store, AgentSessionRegistry sessions, TimeProvider time) =>
            {
                AgentRecord? agent = await store.GetAgentByPortAsync(port);
                if (agent is null || context.Connection.RemoteIpAddress is null ||
                    !SourceAllowList.TryParse(agent.AllowedSources, out SourceAllowList? allowed, out _) ||
                    !allowed.Contains(context.Connection.RemoteIpAddress))
                {
                    return Results.NotFound();
                }

                AgentSession? session = agent.Enabled ? sessions.Get(agent.AgentId) : null;
                return Results.Ok(new AgentStatusResponse(
                    Online: session is not null,
                    LastSeen: session is not null ? time.GetUtcNow() : agent.LastSeen,
                    Version: session?.Hello.Version ?? agent.LastVersion));
            })
            .InZone(RelayZone.Status);
    }

    private static void MapAdminEndpoints(WebApplication app, RelayOptions options)
    {
        RouteGroupBuilder admin = app.MapGroup("/admin").InZone(RelayZone.Admin);
        admin.AddEndpointFilter(async (context, next) =>
        {
            HttpContext http = context.HttpContext;
            string header = http.Request.Headers.Authorization.ToString();
            string? token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
            bool sourceAllowed = http.Connection.RemoteIpAddress is { } remote && options.AdminSources.Contains(remote);
            if (!sourceAllowed || !Credentials.TokensEqual(token, options.AdminToken!))
            {
                app.Logger.LogWarning(
                    "Petición de administración rechazada desde {Remote} ({Reason}).",
                    http.Connection.RemoteIpAddress, sourceAllowed ? "token no válido" : "origen no permitido");
                return Results.Unauthorized();
            }

            try
            {
                return await next(context);
            }
            catch (AdminValidationException ex)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }
        });

        admin.MapPost("/agents", async (CreateAgentRequest request, AgentAdminService agents) =>
        {
            (AgentView agent, EnrollmentIssued enrollment) = await agents.CreateAsync(request.DisplayName, request.Port, request.AllowedSources);
            return Results.Created(
                $"/admin/agents/{agent.AgentId}",
                new CreateAgentResponse(agent.AgentId, agent.Port, enrollment.EnrollmentCode, enrollment.EnrollmentCodeWithHost, enrollment.ExpiresAt, agent));
        });

        admin.MapGet("/agents", async (AgentAdminService agents) => Results.Ok(await agents.ListAsync()));

        admin.MapGet("/agents/{id}", async (string id, AgentAdminService agents) =>
            await agents.GetAsync(id) is { } agent ? Results.Ok(agent) : Results.NotFound());

        admin.MapPatch("/agents/{id}", async (string id, UpdateAgentRequest request, AgentAdminService agents) =>
            await agents.UpdateAsync(id, request.DisplayName, request.AllowedSources) is { } agent ? Results.Ok(agent) : Results.NotFound());

        admin.MapPost("/agents/{id}/disable", async (string id, AgentAdminService agents) =>
            await agents.SetEnabledAsync(id, enabled: false) is { } agent ? Results.Ok(agent) : Results.NotFound());

        admin.MapPost("/agents/{id}/enable", async (string id, AgentAdminService agents) =>
            await agents.SetEnabledAsync(id, enabled: true) is { } agent ? Results.Ok(agent) : Results.NotFound());

        admin.MapPost("/agents/{id}/rotate-enrollment", async (string id, AgentAdminService agents) =>
            await agents.RotateEnrollmentAsync(id) is { } issued ? Results.Ok(issued) : Results.NotFound());

        admin.MapDelete("/agents/{id}", async (string id, AgentAdminService agents) =>
            await agents.DeleteAsync(id) ? Results.NoContent() : Results.NotFound());
    }
}
