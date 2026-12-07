namespace SageConnected.Relay;

/// <summary>
/// Cada escucha HTTP del relay es una "zona". Un endpoint marcado con una zona solo responde en
/// el puerto de esa zona: la API de administración nunca es accesible desde el puerto público.
/// </summary>
public enum RelayZone
{
    Public,
    Admin,
    Status,
}

/// <summary>Metadato de endpoint que indica su zona.</summary>
public sealed record EndpointZone(RelayZone Zone);

internal static class RelayZoneExtensions
{
    public static TBuilder InZone<TBuilder>(this TBuilder builder, RelayZone zone)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new EndpointZone(zone));

    /// <summary>Devuelve 404 si el endpoint pertenece a otra zona que la del puerto de la conexión.</summary>
    public static IApplicationBuilder UseRelayZones(this IApplicationBuilder app, RelayOptions options) =>
        app.Use(async (context, next) =>
        {
            EndpointZone? required = context.GetEndpoint()?.Metadata.GetMetadata<EndpointZone>();
            if (required is not null && ZoneOf(context.Connection.LocalPort, options) != required.Zone)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context).ConfigureAwait(false);
        });

    private static RelayZone? ZoneOf(int localPort, RelayOptions options)
    {
        if (localPort == options.AdminEndPoint.Port)
        {
            return RelayZone.Admin;
        }

        if (localPort == options.StatusEndPoint.Port)
        {
            return RelayZone.Status;
        }

        return localPort == options.PublicEndPoint.Port ? RelayZone.Public : null;
    }
}
