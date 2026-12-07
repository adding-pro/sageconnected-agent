using System.Net;
using System.Net.Http;
using Tunnel.Protocol;

namespace SageConnected.Agent.Tunnel;

/// <summary>
/// Conexiones HTTP/WebSocket hacia el relay: proxy (del sistema o explícito) y validación TLS estándar.
/// La validación TLS solo se desactiva con --insecure-dev, que deja un aviso bien visible en el log.
/// </summary>
public static class RelayHttp
{
    public const string HttpClientName = "relay";

    public static SocketsHttpHandler CreateHandler(Uri? proxyUrl, bool insecureDev)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            // Proxies corporativos con autenticación integrada (NTLM/Kerberos).
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        };

        if (proxyUrl is not null)
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }

        if (insecureDev)
        {
#pragma warning disable CA5359 // Desactivación explícita y solo con --insecure-dev (pruebas locales); se avisa en el log.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
        }

        return handler;
    }

    /// <summary>
    /// Normaliza la dirección del relay: "relay.ejemplo.com" → https://relay.ejemplo.com.
    /// http:// solo se admite con --insecure-dev.
    /// </summary>
    public static Uri NormalizeRelayUrl(string input, bool insecureDev)
    {
        string text = input.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException($"'{input}' no es una dirección de relay válida.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !insecureDev)
        {
            throw new ArgumentException("El relay debe usar https. http:// solo se permite para pruebas locales con --insecure-dev.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    public static Uri WebSocketUri(Uri relayUrl)
    {
        var builder = new UriBuilder(relayUrl)
        {
            Scheme = relayUrl.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = ProtocolConstants.ConnectPath,
        };
        return builder.Uri;
    }

    public static Uri EndpointUri(Uri relayUrl, string path) => new(relayUrl, path);

    /// <summary>Motivo comprensible de un fallo al llamar al relay (los mensajes de .NET están en inglés).</summary>
    public static string DescribeFailure(Exception ex)
    {
        if (ex is TaskCanceledException)
        {
            return "no responde";
        }

        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case System.Security.Authentication.AuthenticationException:
                    return "no se pudo establecer la conexión segura porque el certificado no es válido " +
                           "(¿un proxy o un antivirus inspecciona el tráfico HTTPS?)";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData }:
                    return "no se encuentra el servidor (revise el código o el DNS)";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }:
                    return "conexión rechazada";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut }:
                    return "no responde";
            }
        }

        return ex is HttpRequestException { StatusCode: { } status }
            ? $"respondió con el error HTTP {(int)status}"
            : ex.Message.TrimEnd('.');
    }
}
