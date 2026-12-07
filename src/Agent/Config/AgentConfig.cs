using SageConnected.Agent.Sql;

namespace SageConnected.Agent.Config;

/// <summary>
/// Configuración persistente (config.json). Contiene un único destino SQL y el secreto del agente
/// cifrado con DPAPI. Nunca contiene credenciales SQL.
/// </summary>
public sealed class AgentConfig
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Identificador asignado por el relay en el alta.</summary>
    public string AgentId { get; set; } = string.Empty;

    /// <summary>URL base del relay (https://...).</summary>
    public string RelayUrl { get; set; } = string.Empty;

    /// <summary>Secreto del agente cifrado con DPAPI (ámbito de máquina), en Base64.</summary>
    public string ProtectedSecret { get; set; } = string.Empty;

    /// <summary>Nombre que el relay muestra para este cliente (informativo).</summary>
    public string? DisplayName { get; set; }

    /// <summary>El único servidor SQL al que el agente se conectará jamás.</summary>
    public SqlTargetConfig Target { get; set; } = new();

    /// <summary>Proxy explícito (http://proxy:8080). Vacío = proxy del sistema.</summary>
    public string? ProxyUrl { get; set; }

    public int MaxStreams { get; set; } = 32;

    public int ConnectTimeoutSeconds { get; set; } = 10;

    public int StreamIdleTimeoutMinutes { get; set; } = 30;

    public bool AutoUpdate { get; set; } = true;

    public DateTimeOffset EnrolledAt { get; set; }

    /// <summary>Comprueba que la configuración está completa y es coherente.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(AgentId) || string.IsNullOrWhiteSpace(RelayUrl) || string.IsNullOrWhiteSpace(ProtectedSecret))
        {
            throw new ConfigException("La configuración está incompleta: ejecute de nuevo el asistente (SageConnectedAgent.exe setup).");
        }

        if (string.IsNullOrWhiteSpace(Target.Host) || Target.Port is < 1 or > 65535)
        {
            throw new ConfigException("El destino SQL configurado no es válido: ejecute de nuevo el asistente.");
        }

        if (MaxStreams is < 1 or > 256 || ConnectTimeoutSeconds is < 1 or > 120 || StreamIdleTimeoutMinutes < 1)
        {
            throw new ConfigException("Los límites de config.json no son válidos (MaxStreams 1-256, ConnectTimeoutSeconds 1-120).");
        }

        if (!string.IsNullOrWhiteSpace(ProxyUrl) && !Uri.TryCreate(ProxyUrl, UriKind.Absolute, out _))
        {
            throw new ConfigException("ProxyUrl no es una URL válida (ejemplo: http://proxy.empresa.local:8080).");
        }
    }

    public SqlTarget GetTarget() => new(Target.Host, Target.Port, string.IsNullOrWhiteSpace(Target.Display) ? $"{Target.Host},{Target.Port}" : Target.Display);
}

/// <summary>Destino SQL tal como se guarda: host, puerto TCP y el texto que escribió el usuario.</summary>
public sealed class SqlTargetConfig
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    /// <summary>Texto original (por ejemplo "SERVIDOR\SAGE200") para mostrarlo.</summary>
    public string Display { get; set; } = string.Empty;
}

/// <summary>Error de configuración con un mensaje pensado para el usuario.</summary>
public sealed class ConfigException : Exception
{
    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
