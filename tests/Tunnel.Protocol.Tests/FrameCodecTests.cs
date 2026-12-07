using System.Buffers.Binary;

namespace Tunnel.Protocol.Tests;

public class FrameCodecTests
{
    public static TheoryData<Frame> ValidFrames()
    {
        var hello = new HelloMessage(1, 0, "agt-1", "1.0.0", "PC", "Windows", "sql:1433",
            new SqlCheckResult(true, DateTimeOffset.UnixEpoch, "SQL Server 2019"));
        return new TheoryData<Frame>
        {
            Frame.Hello(hello),
            Frame.HelloAck(new HelloAckMessage(1, 0, "Cliente", "1.2.0", DateTimeOffset.UnixEpoch)),
            Frame.Open(1),
            Frame.OpenOk(7),
            Frame.OpenFail(7, "no se pudo conectar"),
            Frame.Data(uint.MaxValue, new byte[ProtocolConstants.MaxDataPayload]),
            Frame.Data(3, new byte[] { 1, 2, 3 }),
            Frame.WindowUpdate(3, 65536),
            Frame.Close(3, CloseKind.Fin),
            Frame.Close(3, CloseKind.Abort, "motivo"),
            Frame.Ping(123456789),
            Frame.Pong(new byte[8]),
            Frame.Error("timeout", "sin tráfico"),
        };
    }

    [Theory]
    [MemberData(nameof(ValidFrames))]
    public void RoundTrip_preserves_type_stream_and_payload(Frame frame)
    {
        byte[] encoded = FrameCodec.Encode(frame);
        Frame decoded = FrameCodec.Decode(encoded);

        Assert.Equal(frame.Type, decoded.Type);
        Assert.Equal(frame.StreamId, decoded.StreamId);
        Assert.Equal(frame.Payload.ToArray(), decoded.Payload.ToArray());
    }

    [Fact]
    public void Header_is_type_then_big_endian_stream_id()
    {
        byte[] encoded = FrameCodec.Encode(Frame.Data(0x01020304, new byte[] { 0xAA }));
        Assert.Equal(new byte[] { 0x06, 0x01, 0x02, 0x03, 0x04, 0xAA }, encoded);
    }

    [Fact]
    public void Control_messages_round_trip_through_json()
    {
        var hello = new HelloMessage(1, 2, "agt-x", "1.0.0", "SERVIDOR", "Windows 11", "sql01:1433", null);
        Frame frame = FrameCodec.Decode(FrameCodec.Encode(Frame.Hello(hello)));
        HelloMessage parsed = ControlMessages.Deserialize<HelloMessage>(frame.Payload);
        Assert.Equal(hello, parsed);
    }

    public static TheoryData<byte[], string> InvalidMessages()
    {
        static byte[] Raw(byte type, uint streamId, int payloadLength)
        {
            var buffer = new byte[5 + payloadLength];
            buffer[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(1), streamId);
            return buffer;
        }

        byte[] windowZero = Raw((byte)FrameType.WindowUpdate, 1, 4);
        byte[] windowHuge = Raw((byte)FrameType.WindowUpdate, 1, 4);
        BinaryPrimitives.WriteUInt32BigEndian(windowHuge.AsSpan(5), 0x80000000);
        byte[] closeBadKind = Raw((byte)FrameType.Close, 1, 1);
        closeBadKind[5] = 9;

        return new TheoryData<byte[], string>
        {
            { [], "vacía" },
            { [0x06, 0, 0, 0], "cabecera incompleta" },
            { Raw(0x00, 0, 1), "tipo 0" },
            { Raw(0x42, 1, 1), "tipo desconocido" },
            { Raw((byte)FrameType.Open, 1, 10), "OPEN con destino" },
            { Raw((byte)FrameType.Open, 0, 0), "OPEN en stream 0" },
            { Raw((byte)FrameType.OpenOk, 1, 1), "OPEN_OK con datos" },
            { Raw((byte)FrameType.Data, 0, 1), "DATA en stream 0" },
            { Raw((byte)FrameType.Data, 1, 0), "DATA vacía" },
            { Raw((byte)FrameType.Data, 1, ProtocolConstants.MaxDataPayload + 1), "DATA mayor de 64 KiB" },
            { Raw((byte)FrameType.Hello, 1, 2), "HELLO fuera del stream 0" },
            { Raw((byte)FrameType.Hello, 0, 0), "HELLO vacío" },
            { Raw((byte)FrameType.Hello, 0, ProtocolConstants.MaxControlPayload + 1), "HELLO demasiado grande" },
            { Raw((byte)FrameType.Ping, 0, 4), "PING de 4 bytes" },
            { Raw((byte)FrameType.Pong, 2, 8), "PONG fuera del stream 0" },
            { windowZero, "WINDOW_UPDATE 0" },
            { windowHuge, "WINDOW_UPDATE > int.MaxValue" },
            { Raw((byte)FrameType.WindowUpdate, 1, 2), "WINDOW_UPDATE corto" },
            { Raw((byte)FrameType.Close, 1, 0), "CLOSE sin tipo" },
            { closeBadKind, "CLOSE con tipo desconocido" },
            { Raw((byte)FrameType.Close, 1, 1 + ProtocolConstants.MaxCloseReasonBytes + 1), "CLOSE con motivo enorme" },
            { Raw((byte)FrameType.Error, 3, 2), "ERROR fuera del stream 0" },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public void Invalid_frames_are_rejected(byte[] message, string description)
    {
        var ex = Assert.Throws<ProtocolException>(() => FrameCodec.Decode(message));
        Assert.Equal(ErrorCodes.InvalidFrame, ex.Code);
        Assert.False(string.IsNullOrEmpty(description));
    }

    [Fact]
    public void Encoder_refuses_oversized_data()
    {
        var frame = Frame.Data(1, new byte[ProtocolConstants.MaxDataPayload + 1]);
        Assert.Throws<ProtocolException>(() => FrameCodec.Encode(frame));
    }

    [Fact]
    public void Encoder_refuses_open_with_payload()
    {
        var frame = new Frame(FrameType.Open, 1, new byte[] { 1 });
        Assert.Throws<ProtocolException>(() => FrameCodec.Encode(frame));
    }

    [Fact]
    public void Max_frame_size_is_header_plus_64KiB()
    {
        Assert.Equal(5 + 65536, ProtocolConstants.MaxFrameSize);
        byte[] encoded = FrameCodec.Encode(Frame.Data(1, new byte[ProtocolConstants.MaxDataPayload]));
        Assert.Equal(ProtocolConstants.MaxFrameSize, encoded.Length);
        Assert.Throws<ProtocolException>(() => FrameCodec.Decode(new byte[ProtocolConstants.MaxFrameSize + 1]));
    }

    [Fact]
    public void Close_reason_is_truncated_without_breaking_utf8()
    {
        string reason = new('ñ', 1000);
        Frame frame = Frame.Close(1, CloseKind.Abort, reason);
        Frame decoded = FrameCodec.Decode(FrameCodec.Encode(frame));
        string parsed = decoded.ReadCloseReason();
        Assert.True(parsed.Length > 0);
        Assert.DoesNotContain('�', parsed);
    }

    [Fact]
    public void Invalid_json_in_control_message_is_a_protocol_error()
    {
        var frame = new Frame(FrameType.Hello, 0, "{no es json"u8.ToArray());
        Assert.Throws<ProtocolException>(() => ControlMessages.Deserialize<HelloMessage>(frame.Payload));
    }
}
