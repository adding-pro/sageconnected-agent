using System.Net;

namespace SageConnected.Relay;

/// <summary>
/// Configuración del relay (sección "Relay" de appsettings.json o variables de entorno Relay__*).
/// El token de administración se lee de la variable de entorno RELAY_ADMIN_TOKEN.
/// </summary>
public sealed class RelayOptions
{
    public const string SectionName = "Relay";
    public const string AdminTokenEnvironmentVariable = "RELAY_ADMIN_TOKEN";

    /// <summary>Escucha HTTP pública (detrás de Nginx): WebSocket de agentes, alta y manifiesto de actualización.</summary>
    public string PublicListen { get; set; } = "0.0.0.0:8080";

    /// <summary>Escucha de la API de administración (localhost o puerto interno separado).</summary>
    public string AdminListen { get; set; } = "127.0.0.1:8081";

    /// <summary>Escucha del endpoint de estado para SageConnected. Vacío = TunnelBindAddress:8082.</summary>
    public string StatusListen { get; set; } = string.Empty;

    /// <summary>IP interna (red Docker) donde se abren los puertos de túnel. Nunca 0.0.0.0 ni ::.</summary>
    public string TunnelBindAddress { get; set; } = string.Empty;

    /// <summary>Primer puerto del rango asignable a agentes.</summary>
    public int PortRangeStart { get; set; } = 20000;

    /// <summary>Último puerto del rango asignable a agentes.</summary>
    public int PortRangeEnd { get; set; } = 20999;

    /// <summary>Ruta de la base de datos SQLite (en un volumen persistente).</summary>
    public string DatabasePath { get; set; } = "/data/relay.db";

    /// <summary>URL pública del relay que se entrega al agente en el alta (por ejemplo https://relay.ejemplo.com).</summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Token de administración (mínimo 32 caracteres). Si está vacío se toma de RELAY_ADMIN_TOKEN.</summary>
    public string? AdminToken { get; set; }

    /// <summary>
    /// Orígenes desde los que se acepta la API de administración (además del token). Vacía: solo loopback.
    /// </summary>
    /// <remarks>
    /// Las listas empiezan vacías y el valor por defecto se aplica en <see cref="Validate"/>: el enlazado de
    /// configuración añade elementos a una lista existente en lugar de sustituirla, y así lo configurado
    /// sustituye de verdad al valor por defecto.
    /// </remarks>
    public List<string> AdminAllowedSources { get; set; } = [];

    /// <summary>Proxies (Nginx) cuya cabecera X-Real-IP se usa para registrar la IP del cliente. Vacía: solo loopback.</summary>
    public List<string> TrustedProxies { get; set; } = [];

    /// <summary>Máximo de streams simultáneos por agente.</summary>
    public int MaxStreamsPerAgent { get; set; } = 32;

    /// <summary>Segundos que se espera la respuesta del agente a un OPEN.</summary>
    public int OpenTimeoutSeconds { get; set; } = 15;

    /// <summary>Minutos sin tráfico tras los que se cierra un stream.</summary>
    public int StreamIdleTimeoutMinutes { get; set; } = 30;

    /// <summary>Versión mínima de agente aceptada; las anteriores reciben 426.</summary>
    public string MinAgentVersion { get; set; } = "1.0.0";

    /// <summary>Ruta del manifiesto firmado de la última versión del agente.</summary>
    public string UpdateManifestPath { get; set; } = "/data/update-manifest.json";

    /// <summary>Días de validez de un código de alta.</summary>
    public int EnrollmentCodeValidityDays { get; set; } = 7;

    internal IPEndPoint PublicEndPoint { get; private set; } = null!;

    internal IPEndPoint AdminEndPoint { get; private set; } = null!;

    internal IPEndPoint StatusEndPoint { get; private set; } = null!;

    internal IPAddress TunnelAddress { get; private set; } = null!;

    internal Version MinimumAgentVersion { get; private set; } = null!;

    private static readonly string[] LoopbackSources = ["127.0.0.1/32", "::1/128"];

    internal SourceAllowList AdminSources { get; private set; } = null!;

    internal SourceAllowList ProxySources { get; private set; } = null!;

    /// <summary>
    /// Valida la configuración. El relay se niega a arrancar si algo es inseguro, en particular si
    /// los puertos de túnel se abrirían en todas las interfaces.
    /// </summary>
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(AdminToken))
        {
            AdminToken = Environment.GetEnvironmentVariable(AdminTokenEnvironmentVariable);
        }

        if (string.IsNullOrWhiteSpace(AdminToken) || AdminToken.Length < 32)
        {
            throw Invalid($"Falta el token de administración: defina {AdminTokenEnvironmentVariable} con al menos 32 caracteres aleatorios.");
        }

        if (!IPAddress.TryParse(TunnelBindAddress, out IPAddress? tunnelAddress))
        {
            throw Invalid("Relay:TunnelBindAddress debe ser la IP interna de la red Docker (por ejemplo 172.30.0.10).");
        }

        if (IsWildcard(tunnelAddress))
        {
            throw Invalid("Relay:TunnelBindAddress no puede ser 0.0.0.0 ni '::': los puertos de túnel solo se abren en la red interna.");
        }

        TunnelAddress = tunnelAddress;
        PublicEndPoint = ParseEndPoint(PublicListen, nameof(PublicListen));
        AdminEndPoint = ParseEndPoint(AdminListen, nameof(AdminListen));
        StatusEndPoint = string.IsNullOrWhiteSpace(StatusListen)
            ? new IPEndPoint(tunnelAddress, 8082)
            : ParseEndPoint(StatusListen, nameof(StatusListen));

        if (IsWildcard(StatusEndPoint.Address))
        {
            throw Invalid("Relay:StatusListen no puede usar 0.0.0.0 ni '::': el estado solo se publica en la red interna.");
        }

        if (PortRangeStart < 1024 || PortRangeEnd > 65535 || PortRangeStart > PortRangeEnd)
        {
            throw Invalid("Relay:PortRangeStart/PortRangeEnd no forman un rango válido entre 1024 y 65535.");
        }

        int[] servicePorts = [PublicEndPoint.Port, AdminEndPoint.Port, StatusEndPoint.Port];
        if (servicePorts.Distinct().Count() != servicePorts.Length)
        {
            throw Invalid("Los puertos público, de administración y de estado deben ser distintos.");
        }

        if (servicePorts.Any(p => p >= PortRangeStart && p <= PortRangeEnd))
        {
            throw Invalid("Los puertos de servicio no pueden estar dentro del rango de puertos de túnel.");
        }

        if (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out Uri? publicUrl) || publicUrl.Scheme is not ("https" or "http"))
        {
            throw Invalid("Relay:PublicBaseUrl debe ser la URL pública del relay (https://...).");
        }

        if (!Version.TryParse(MinAgentVersion, out Version? minVersion))
        {
            throw Invalid("Relay:MinAgentVersion no es una versión válida.");
        }

        MinimumAgentVersion = minVersion;

        if (AdminAllowedSources.Count == 0)
        {
            AdminAllowedSources = [.. LoopbackSources];
        }

        if (TrustedProxies.Count == 0)
        {
            TrustedProxies = [.. LoopbackSources];
        }

        if (!SourceAllowList.TryParse(AdminAllowedSources, out SourceAllowList? adminSources, out string? adminError))
        {
            throw Invalid($"Relay:AdminAllowedSources no es válido: {adminError}");
        }

        AdminSources = adminSources;
        ProxySources = SourceAllowList.TryParse(TrustedProxies, out SourceAllowList? proxies, out string? proxyError)
            ? proxies
            : throw Invalid($"Relay:TrustedProxies no es válido: {proxyError}");

        if (MaxStreamsPerAgent is < 1 or > 1024 || OpenTimeoutSeconds < 1 || StreamIdleTimeoutMinutes < 1 || EnrollmentCodeValidityDays < 1)
        {
            throw Invalid("Límites no válidos (MaxStreamsPerAgent, OpenTimeoutSeconds, StreamIdleTimeoutMinutes, EnrollmentCodeValidityDays).");
        }
    }

    internal static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
        address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None);

    private static IPEndPoint ParseEndPoint(string value, string name) =>
        IPEndPoint.TryParse(value, out IPEndPoint? endPoint) && endPoint.Port > 0
            ? endPoint
            : throw Invalid($"Relay:{name} debe tener la forma IP:puerto (valor actual: '{value}').");

    private static InvalidOperationException Invalid(string message) =>
        new($"Configuración del relay no válida. {message}");
}
