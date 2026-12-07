using System.Buffers.Binary;
using System.Text;

namespace Tunnel.Protocol;

/// <summary>
/// Una trama del protocolo: <c>tipo (1 byte) | streamId (4 bytes, big endian) | carga útil</c>.
/// </summary>
public readonly record struct Frame(FrameType Type, uint StreamId, ReadOnlyMemory<byte> Payload)
{
    public static Frame Hello(HelloMessage message) =>
        new(FrameType.Hello, 0, ControlMessages.Serialize(message));

    public static Frame HelloAck(HelloAckMessage message) =>
        new(FrameType.HelloAck, 0, ControlMessages.Serialize(message));

    public static Frame Error(string code, string message) =>
        new(FrameType.Error, 0, ControlMessages.Serialize(new ErrorMessage(code, message)));

    /// <summary>OPEN no lleva carga útil: el relay no puede indicar ningún destino.</summary>
    public static Frame Open(uint streamId) => new(FrameType.Open, streamId, ReadOnlyMemory<byte>.Empty);

    public static Frame OpenOk(uint streamId) => new(FrameType.OpenOk, streamId, ReadOnlyMemory<byte>.Empty);

    public static Frame OpenFail(uint streamId, string reason) =>
        new(FrameType.OpenFail, streamId, Utf8Truncate(reason, ProtocolConstants.MaxCloseReasonBytes));

    public static Frame Data(uint streamId, ReadOnlyMemory<byte> payload) => new(FrameType.Data, streamId, payload);

    public static Frame WindowUpdate(uint streamId, int increment)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, checked((uint)increment));
        return new Frame(FrameType.WindowUpdate, streamId, payload);
    }

    public static Frame Close(uint streamId, CloseKind kind, string? reason = null)
    {
        byte[] reasonBytes = reason is null ? [] : Utf8Truncate(reason, ProtocolConstants.MaxCloseReasonBytes);
        var payload = new byte[1 + reasonBytes.Length];
        payload[0] = (byte)kind;
        reasonBytes.CopyTo(payload, 1);
        return new Frame(FrameType.Close, streamId, payload);
    }

    public static Frame Ping(long timestamp)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, timestamp);
        return new Frame(FrameType.Ping, 0, payload);
    }

    public static Frame Pong(ReadOnlyMemory<byte> pingPayload) => new(FrameType.Pong, 0, pingPayload);

    /// <summary>Incremento de ventana de una trama WINDOW_UPDATE ya validada.</summary>
    public int ReadWindowIncrement() => (int)BinaryPrimitives.ReadUInt32BigEndian(Payload.Span);

    /// <summary>Tipo de cierre de una trama CLOSE ya validada.</summary>
    public CloseKind ReadCloseKind() => (CloseKind)Payload.Span[0];

    /// <summary>Motivo (texto UTF-8) de una trama CLOSE.</summary>
    public string ReadCloseReason() => Encoding.UTF8.GetString(Payload.Span[1..]);

    /// <summary>Texto UTF-8 de la carga útil (OPEN_FAIL).</summary>
    public string ReadText() => Encoding.UTF8.GetString(Payload.Span);

    public override string ToString() => $"{Type}(stream={StreamId}, {Payload.Length} bytes)";

    /// <summary>Convierte a UTF-8 y recorta sin partir un carácter multibyte.</summary>
    internal static byte[] Utf8Truncate(string text, int maxBytes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return bytes;
        }

        int length = maxBytes;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return bytes[..length];
    }
}
