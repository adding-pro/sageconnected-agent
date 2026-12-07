using System.Net;

namespace SageConnected.Relay;

/// <summary>
/// IP del cliente para registros y limitación de peticiones. Solo se confía en X-Real-IP si la
/// petición llega desde un proxy de confianza (Nginx). Nunca se usa para decisiones de aislamiento.
/// </summary>
internal static class ClientAddress
{
    public static string Get(HttpContext context, RelayOptions options)
    {
        IPAddress? remote = context.Connection.RemoteIpAddress;
        if (remote is null)
        {
            return "desconocida";
        }

        remote = SourceAllowList.Normalize(remote);
        if (options.ProxySources.Contains(remote) &&
            IPAddress.TryParse(context.Request.Headers["X-Real-IP"].ToString(), out IPAddress? forwarded))
        {
            return forwarded.ToString();
        }

        return remote.ToString();
    }
}
