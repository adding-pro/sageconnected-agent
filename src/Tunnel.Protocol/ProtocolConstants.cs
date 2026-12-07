namespace Tunnel.Protocol;

/// <summary>
/// Constantes del protocolo de túnel v1. Están documentadas en docs/TUNNEL.md.
/// </summary>
public static class ProtocolConstants
{
    /// <summary>Versión mayor del protocolo. El relay rechaza versiones mayores desconocidas.</summary>
    public const int ProtocolMajor = 1;

    /// <summary>Versión menor del protocolo (cambios compatibles).</summary>
    public const int ProtocolMinor = 0;

    /// <summary>Cabecera de cada trama: tipo (1 byte) + streamId (4 bytes, big endian).</summary>
    public const int HeaderSize = 5;

    /// <summary>Tamaño máximo de la carga útil de una trama DATA (64 KiB).</summary>
    public const int MaxDataPayload = 64 * 1024;

    /// <summary>Tamaño máximo de la carga útil de una trama de control (HELLO, ERROR...).</summary>
    public const int MaxControlPayload = 16 * 1024;

    /// <summary>Tamaño máximo de un mensaje WebSocket (= una trama).</summary>
    public const int MaxFrameSize = HeaderSize + MaxDataPayload;

    /// <summary>Ventana inicial de control de flujo por stream y sentido (256 KiB).</summary>
    public const int InitialWindow = 256 * 1024;

    /// <summary>Longitud máxima del texto de motivo en CLOSE.</summary>
    public const int MaxCloseReasonBytes = 512;

    /// <summary>Ruta WebSocket a la que se conecta el agente.</summary>
    public const string ConnectPath = "/agent/v1/connect";

    /// <summary>Ruta HTTPS de alta (enrolment) del agente.</summary>
    public const string EnrollPath = "/agent/v1/enroll";

    /// <summary>Ruta HTTPS del manifiesto de actualización.</summary>
    public const string UpdatePath = "/agent/v1/update";

    /// <summary>Cabecera con el identificador del agente.</summary>
    public const string AgentIdHeader = "X-Agent-Id";

    /// <summary>Cabecera con la versión del agente.</summary>
    public const string AgentVersionHeader = "X-Agent-Version";
}
