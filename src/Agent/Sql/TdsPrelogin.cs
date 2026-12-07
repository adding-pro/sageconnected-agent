using System.Buffers.Binary;
using System.Globalization;

namespace SageConnected.Agent.Sql;

/// <summary>Valor ENCRYPTION de la respuesta PRELOGIN (MS-TDS 2.2.6.5).</summary>
public enum TdsEncryption : byte
{
    Off = 0x00,
    On = 0x01,
    NotSupported = 0x02,
    Required = 0x03,
}

/// <summary>Datos útiles de una respuesta PRELOGIN: versión del servidor y su política de cifrado.</summary>
public sealed record PreloginResponse(int Major, int Minor, int Build, int SubBuild, TdsEncryption? Encryption)
{
    public string VersionText => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Build}.{SubBuild}");

    /// <summary>Nombre comercial aproximado según la versión mayor.</summary>
    public string ProductName => Major switch
    {
        17 => "SQL Server 2025",
        16 => "SQL Server 2022",
        15 => "SQL Server 2019",
        14 => "SQL Server 2017",
        13 => "SQL Server 2016",
        12 => "SQL Server 2014",
        11 => "SQL Server 2012",
        10 when Minor >= 50 => "SQL Server 2008 R2",
        10 => "SQL Server 2008",
        9 => "SQL Server 2005",
        _ => $"SQL Server (versión {Major})",
    };

    public string EncryptionText => Encryption switch
    {
        TdsEncryption.Required => "cifrado obligatorio",
        TdsEncryption.Off or TdsEncryption.On => "cifrado disponible",
        TdsEncryption.NotSupported => "sin soporte de cifrado",
        _ => "cifrado desconocido",
    };

    public override string ToString() => $"{ProductName} ({VersionText}), {EncryptionText}";
}

/// <summary>
/// Construcción y análisis del paquete TDS PRELOGIN. Solo se usa para confirmar que el destino es
/// un SQL Server y mostrar su versión: no hay inicio de sesión ni credenciales.
/// </summary>
public static class TdsPrelogin
{
    public const byte PacketTypePrelogin = 0x12;
    public const byte PacketTypeTabularResult = 0x04;
    private const int HeaderLength = 8;

    private const byte TokenVersion = 0x00;
    private const byte TokenEncryption = 0x01;
    private const byte TokenInstOpt = 0x02;
    private const byte TokenThreadId = 0x03;
    private const byte TokenMars = 0x04;
    private const byte TokenTerminator = 0xFF;

    /// <summary>Paquete PRELOGIN mínimo (versión de cliente, cifrado OFF, sin instancia, sin MARS).</summary>
    public static byte[] BuildRequest()
    {
        (byte Token, byte[] Data)[] options =
        [
            (TokenVersion, [(byte)AgentInfo.Version.Major, (byte)AgentInfo.Version.Minor, 0, 0, 0, 0]),
            (TokenEncryption, [(byte)TdsEncryption.Off]),
            (TokenInstOpt, [0x00]),
            (TokenThreadId, [0, 0, 0, 0]),
            (TokenMars, [0x00]),
        ];

        int tableLength = (options.Length * 5) + 1;
        int payloadLength = tableLength + options.Sum(o => o.Data.Length);
        byte[] packet = new byte[HeaderLength + payloadLength];
        packet[0] = PacketTypePrelogin;
        packet[1] = 0x01; // Fin del mensaje.
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[6] = 0x01; // Número de paquete.

        int tablePosition = HeaderLength;
        int dataOffset = tableLength;
        foreach ((byte token, byte[] data) in options)
        {
            packet[tablePosition] = token;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(tablePosition + 1), (ushort)dataOffset);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(tablePosition + 3), (ushort)data.Length);
            data.CopyTo(packet, HeaderLength + dataOffset);
            tablePosition += 5;
            dataOffset += data.Length;
        }

        packet[tablePosition] = TokenTerminator;
        return packet;
    }

    /// <summary>Longitud total del paquete según su cabecera (necesita al menos 4 bytes).</summary>
    public static int ReadPacketLength(ReadOnlySpan<byte> header) => BinaryPrimitives.ReadUInt16BigEndian(header[2..4]);

    /// <summary>Interpreta la respuesta del servidor. Lanza <see cref="FormatException"/> si no es TDS válido.</summary>
    public static PreloginResponse ParseResponse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength)
        {
            throw new FormatException("Respuesta demasiado corta: no parece un SQL Server.");
        }

        if (packet[0] != PacketTypeTabularResult)
        {
            throw new FormatException($"Tipo de paquete inesperado 0x{packet[0]:X2}: no parece un SQL Server.");
        }

        int length = ReadPacketLength(packet);
        if (length < HeaderLength || length > packet.Length)
        {
            throw new FormatException("Longitud de paquete TDS no válida.");
        }

        ReadOnlySpan<byte> payload = packet[HeaderLength..length];
        PreloginResponse? result = null;
        TdsEncryption? encryption = null;
        int position = 0;
        while (true)
        {
            if (position >= payload.Length)
            {
                throw new FormatException("Falta el terminador de opciones PRELOGIN.");
            }

            byte token = payload[position];
            if (token == TokenTerminator)
            {
                break;
            }

            if (position + 5 > payload.Length)
            {
                throw new FormatException("Tabla de opciones PRELOGIN truncada.");
            }

            int offset = BinaryPrimitives.ReadUInt16BigEndian(payload[(position + 1)..]);
            int size = BinaryPrimitives.ReadUInt16BigEndian(payload[(position + 3)..]);
            if (offset + size > payload.Length)
            {
                throw new FormatException("Opción PRELOGIN fuera de los límites del paquete.");
            }

            ReadOnlySpan<byte> data = payload.Slice(offset, size);
            if (token == TokenVersion && size >= 6)
            {
                result = new PreloginResponse(
                    data[0],
                    data[1],
                    BinaryPrimitives.ReadUInt16BigEndian(data[2..4]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[4..6]),
                    null);
            }
            else if (token == TokenEncryption && size >= 1)
            {
                encryption = (TdsEncryption)data[0];
            }

            position += 5;
        }

        return (result ?? throw new FormatException("La respuesta PRELOGIN no incluye la versión del servidor.")) with { Encryption = encryption };
    }
}
