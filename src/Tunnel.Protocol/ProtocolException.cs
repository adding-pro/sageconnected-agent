namespace Tunnel.Protocol;

/// <summary>
/// Violación del protocolo detectada al leer o escribir tramas. Provoca el cierre de la conexión.
/// </summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>Código corto y estable del error (por ejemplo "invalid_frame").</summary>
    public string Code { get; }
}

/// <summary>Códigos de error del protocolo usados en las tramas ERROR.</summary>
public static class ErrorCodes
{
    public const string InvalidFrame = "invalid_frame";
    public const string FlowControl = "flow_control";
    public const string UnexpectedFrame = "unexpected_frame";
    public const string UnsupportedProtocol = "unsupported_protocol";
    public const string Replaced = "replaced";
    public const string Shutdown = "shutdown";
    public const string Timeout = "timeout";
    public const string Disabled = "disabled";
}
