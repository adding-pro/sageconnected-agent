using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tunnel.Protocol;

/// <summary>Resultado de la última comprobación local del servidor SQL (TCP + PRELOGIN).</summary>
public sealed record SqlCheckResult(bool Ok, DateTimeOffset CheckedAt, string Detail);

/// <summary>Primer mensaje del agente tras abrir el WebSocket.</summary>
public sealed record HelloMessage(
    int ProtocolMajor,
    int ProtocolMinor,
    string AgentId,
    string Version,
    string MachineName,
    string Os,
    string Target,
    SqlCheckResult? LastSqlCheck);

/// <summary>Respuesta del relay al HELLO.</summary>
public sealed record HelloAckMessage(
    int ProtocolMajor,
    int ProtocolMinor,
    string DisplayName,
    string? LatestAgentVersion,
    DateTimeOffset ServerTime);

/// <summary>Error de conexión: el emisor cierra la conexión después de enviarlo.</summary>
public sealed record ErrorMessage(string Code, string Message);

/// <summary>Serialización JSON (UTF-8, camelCase) de los mensajes de control.</summary>
public static class ControlMessages
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Options);

    public static T Deserialize<T>(ReadOnlyMemory<byte> payload)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload.Span, Options)
                ?? throw new ProtocolException(ErrorCodes.InvalidFrame, $"Mensaje {typeof(T).Name} vacío.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"Mensaje {typeof(T).Name} no válido: {ex.Message}");
        }
    }
}
