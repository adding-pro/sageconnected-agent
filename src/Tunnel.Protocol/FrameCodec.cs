using System.Buffers.Binary;

namespace Tunnel.Protocol;

/// <summary>
/// Codifica y decodifica tramas validando estrictamente tipo, streamId y tamaños.
/// Cualquier trama no válida produce una <see cref="ProtocolException"/>.
/// </summary>
public static class FrameCodec
{
    /// <summary>Tamaño en bytes de la trama codificada.</summary>
    public static int GetEncodedLength(in Frame frame) => ProtocolConstants.HeaderSize + frame.Payload.Length;

    /// <summary>Codifica la trama en un array nuevo.</summary>
    public static byte[] Encode(in Frame frame)
    {
        var buffer = new byte[GetEncodedLength(frame)];
        Encode(frame, buffer);
        return buffer;
    }

    /// <summary>Codifica la trama en <paramref name="destination"/> y devuelve los bytes escritos.</summary>
    public static int Encode(in Frame frame, Span<byte> destination)
    {
        Validate(frame.Type, frame.StreamId, frame.Payload.Span);
        int length = GetEncodedLength(frame);
        if (destination.Length < length)
        {
            throw new ArgumentException("Buffer de destino insuficiente.", nameof(destination));
        }

        destination[0] = (byte)frame.Type;
        BinaryPrimitives.WriteUInt32BigEndian(destination[1..5], frame.StreamId);
        frame.Payload.Span.CopyTo(destination[ProtocolConstants.HeaderSize..]);
        return length;
    }

    /// <summary>
    /// Decodifica un mensaje completo. La carga útil devuelta referencia la memoria de entrada
    /// (no se copia), así que el llamante no debe reutilizar ese buffer mientras use la trama.
    /// </summary>
    public static Frame Decode(ReadOnlyMemory<byte> message)
    {
        ReadOnlySpan<byte> span = message.Span;
        if (span.Length < ProtocolConstants.HeaderSize)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"Trama demasiado corta ({span.Length} bytes).");
        }

        if (span.Length > ProtocolConstants.MaxFrameSize)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"Trama demasiado grande ({span.Length} bytes).");
        }

        var type = (FrameType)span[0];
        uint streamId = BinaryPrimitives.ReadUInt32BigEndian(span[1..5]);
        ReadOnlyMemory<byte> payload = message[ProtocolConstants.HeaderSize..];
        Validate(type, streamId, payload.Span);
        return new Frame(type, streamId, payload);
    }

    /// <summary>Valida las reglas de cada tipo de trama (ver docs/TUNNEL.md).</summary>
    public static void Validate(FrameType type, uint streamId, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case FrameType.Hello:
            case FrameType.HelloAck:
            case FrameType.Error:
                RequireConnectionScope(type, streamId);
                RequireLength(type, payload.Length, 1, ProtocolConstants.MaxControlPayload);
                break;

            case FrameType.Ping:
            case FrameType.Pong:
                RequireConnectionScope(type, streamId);
                RequireLength(type, payload.Length, 8, 8);
                break;

            case FrameType.Open:
            case FrameType.OpenOk:
                // OPEN no lleva destino ni ningún otro dato: la carga útil debe estar vacía.
                RequireStreamScope(type, streamId);
                RequireLength(type, payload.Length, 0, 0);
                break;

            case FrameType.OpenFail:
                RequireStreamScope(type, streamId);
                RequireLength(type, payload.Length, 0, ProtocolConstants.MaxCloseReasonBytes);
                break;

            case FrameType.Data:
                RequireStreamScope(type, streamId);
                RequireLength(type, payload.Length, 1, ProtocolConstants.MaxDataPayload);
                break;

            case FrameType.WindowUpdate:
                RequireStreamScope(type, streamId);
                RequireLength(type, payload.Length, 4, 4);
                uint increment = BinaryPrimitives.ReadUInt32BigEndian(payload);
                if (increment == 0 || increment > int.MaxValue)
                {
                    throw new ProtocolException(ErrorCodes.InvalidFrame, $"Incremento de ventana no válido: {increment}.");
                }

                break;

            case FrameType.Close:
                RequireStreamScope(type, streamId);
                RequireLength(type, payload.Length, 1, 1 + ProtocolConstants.MaxCloseReasonBytes);
                if (payload[0] is not ((byte)CloseKind.Fin or (byte)CloseKind.Abort))
                {
                    throw new ProtocolException(ErrorCodes.InvalidFrame, $"Tipo de CLOSE desconocido: {payload[0]}.");
                }

                break;

            default:
                throw new ProtocolException(ErrorCodes.InvalidFrame, $"Tipo de trama desconocido: 0x{(byte)type:X2}.");
        }
    }

    private static void RequireConnectionScope(FrameType type, uint streamId)
    {
        if (streamId != 0)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"{type} debe usar streamId 0.");
        }
    }

    private static void RequireStreamScope(FrameType type, uint streamId)
    {
        if (streamId == 0)
        {
            throw new ProtocolException(ErrorCodes.InvalidFrame, $"{type} requiere un streamId distinto de 0.");
        }
    }

    private static void RequireLength(FrameType type, int length, int min, int max)
    {
        if (length < min || length > max)
        {
            throw new ProtocolException(
                ErrorCodes.InvalidFrame,
                $"Longitud de carga útil no válida para {type}: {length} bytes (permitido {min}-{max}).");
        }
    }
}
