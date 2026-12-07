using System.Buffers.Binary;
using System.Text;
using SageConnected.Agent.Sql;

namespace SageConnected.Agent.Tests;

public class TdsPreloginTests
{
    // Respuestas PRELOGIN construidas byte a byte según MS-TDS 2.2.6.5 (cabecera de 8 bytes, tabla de
    // opciones token/offset/longitud terminada en 0xFF y datos), con los valores que devuelven esas versiones.
    private const string SqlServer2019 =
        "0401002500000100" + "0000150006" + "01001B0001" + "02001C0001" + "03001D0000" + "FF" + "0F0007D00000" + "00" + "00";

    private const string SqlServer2022WithMars =
        "0401002B00000100" + "00001A0006" + "0100200001" + "0200210001" + "0300220000" + "0400220001" + "FF" + "100003E80006" + "00" + "00" + "00";

    private const string SqlServer2008R2EncryptionRequired =
        "0401002500000100" + "0000150006" + "01001B0001" + "02001C0001" + "03001D0000" + "FF" + "0A3206400000" + "03" + "00";

    [Theory]
    [InlineData(SqlServer2019, 15, 0, 2000, 0, TdsEncryption.Off, "SQL Server 2019")]
    [InlineData(SqlServer2022WithMars, 16, 0, 1000, 6, TdsEncryption.Off, "SQL Server 2022")]
    [InlineData(SqlServer2008R2EncryptionRequired, 10, 50, 1600, 0, TdsEncryption.Required, "SQL Server 2008 R2")]
    public void Parses_server_versions(string hex, int major, int minor, int build, int subBuild, TdsEncryption encryption, string product)
    {
        PreloginResponse response = TdsPrelogin.ParseResponse(Convert.FromHexString(hex));

        Assert.Equal(major, response.Major);
        Assert.Equal(minor, response.Minor);
        Assert.Equal(build, response.Build);
        Assert.Equal(subBuild, response.SubBuild);
        Assert.Equal(encryption, response.Encryption);
        Assert.Equal(product, response.ProductName);
    }

    [Fact]
    public void Describes_the_server_for_the_wizard()
    {
        PreloginResponse response = TdsPrelogin.ParseResponse(Convert.FromHexString(SqlServer2008R2EncryptionRequired));
        Assert.Equal("SQL Server 2008 R2 (10.50.1600.0), cifrado obligatorio", response.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("04010025")] // Más corto que la cabecera.
    [InlineData("485454502F312E31203230300D0A")] // "HTTP/1.1 200\r\n": no es TDS.
    [InlineData("0401FFFF00000100" + "0000150006" + "FF")] // La longitud declarada supera los datos.
    [InlineData("0401000D00000100" + "0300050000")] // Sin terminador.
    [InlineData("0401001200000100" + "0000F00006" + "FF" + "0000000000")] // Opción fuera de límites.
    [InlineData("0401000B00000100" + "010006")] // Tabla truncada.
    [InlineData("0401001000000100" + "0100060001" + "FF" + "00" + "00")] // Sin versión.
    public void Rejects_anything_that_is_not_a_valid_prelogin_response(string hex)
    {
        Assert.Throws<FormatException>(() => TdsPrelogin.ParseResponse(Convert.FromHexString(hex)));
    }

    [Fact]
    public void Builds_a_well_formed_prelogin_request()
    {
        byte[] request = TdsPrelogin.BuildRequest();

        Assert.Equal(TdsPrelogin.PacketTypePrelogin, request[0]);
        Assert.Equal(0x01, request[1]); // Fin de mensaje.
        Assert.Equal(request.Length, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(2)));

        // Tabla de opciones: VERSION, ENCRYPTION, INSTOPT, THREADID, MARS y terminador.
        byte[] tokens = [request[8], request[13], request[18], request[23], request[28], request[33]];
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0xFF }, tokens);

        // Cifrado OFF y sin nombre de instancia ni credenciales.
        int encryptionOffset = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(14));
        Assert.Equal((byte)TdsEncryption.Off, request[8 + encryptionOffset]);

        // Como respuesta (tipo 0x04) se interpreta con el mismo analizador: la estructura es coherente.
        byte[] asResponse = (byte[])request.Clone();
        asResponse[0] = TdsPrelogin.PacketTypeTabularResult;
        PreloginResponse parsed = TdsPrelogin.ParseResponse(asResponse);
        Assert.Equal(AgentInfo.Version.Major, parsed.Major);
    }
}

public class SqlTargetSpecTests
{
    [Theory]
    [InlineData("SERVIDOR\\SAGE200", "SERVIDOR", "SAGE200", null)]
    [InlineData("SERVIDOR", "SERVIDOR", null, null)]
    [InlineData("192.168.1.10,1433", "192.168.1.10", null, 1433)]
    [InlineData("sql.empresa.local:1500", "sql.empresa.local", null, 1500)]
    [InlineData("tcp:SERVIDOR,1500", "SERVIDOR", null, 1500)]
    [InlineData(" SERVIDOR\\SAGE200 , 49712 ", "SERVIDOR", "SAGE200", 49712)]
    [InlineData(".", "localhost", null, null)]
    [InlineData("(local)\\SQLEXPRESS", "localhost", "SQLEXPRESS", null)]
    [InlineData("SERVIDOR\\MSSQLSERVER", "SERVIDOR", null, null)]
    [InlineData("::1", "::1", null, null)]
    public void Parses_valid_targets(string input, string host, string? instance, int? port)
    {
        Assert.True(SqlTargetSpec.TryParse(input, out SqlTargetSpec? spec, out string? error), error);
        Assert.Equal(host, spec!.Host);
        Assert.Equal(instance, spec.Instance);
        Assert.Equal(port, spec.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("SERVIDOR,99999")]
    [InlineData("SERVIDOR,0")]
    [InlineData("SERVIDOR,abc")]
    [InlineData("SERVIDOR\\")]
    [InlineData("SERVIDOR\\INSTANCIA CON ESPACIOS")]
    [InlineData("SERVIDOR\\NOMBREDEINSTANCIAMUYLARGO")]
    [InlineData("servidor con espacios")]
    [InlineData(",1433")]
    public void Rejects_invalid_targets(string input)
    {
        Assert.False(SqlTargetSpec.TryParse(input, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Target_text_shows_display_and_host_port()
    {
        var target = new SqlTarget("10.0.0.5", 49712, "SERVIDOR\\SAGE200");
        Assert.Equal("10.0.0.5:49712", target.HostPort);
        Assert.Equal("SERVIDOR\\SAGE200 (10.0.0.5:49712)", target.ToString());
    }
}

public class SqlBrowserTests
{
    [Fact]
    public void Parses_instances_from_a_server_response()
    {
        byte[] response = Response(
            "ServerName;SRV;InstanceName;SAGE200;IsClustered;No;Version;15.0.2000.5;tcp;49712;;" +
            "ServerName;SRV;InstanceName;MSSQLSERVER;IsClustered;No;Version;16.0.1000.6;tcp;1433;;" +
            "ServerName;SRV;InstanceName;SINTCP;IsClustered;No;Version;14.0.1000.169;np;\\\\SRV\\pipe\\sql\\query;;");

        IReadOnlyList<SqlInstanceInfo> instances = SqlBrowser.ParseResponse(response, "SRV", "red local");

        Assert.Equal(3, instances.Count);
        Assert.Equal("SAGE200", instances[0].Instance);
        Assert.Equal(49712, instances[0].TcpPort);
        Assert.Equal("15.0.2000.5", instances[0].Version);
        Assert.Equal("SRV\\SAGE200", instances[0].Display);
        Assert.Null(instances[1].Instance); // Instancia por defecto.
        Assert.Equal(1433, instances[1].TcpPort);
        Assert.Null(instances[2].TcpPort); // TCP deshabilitado.
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x04, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x05, 0x00, (byte)'h', (byte)'o', (byte)'l', (byte)'a', (byte)';' })]
    public void Ignores_malformed_responses(byte[] response)
    {
        Assert.Empty(SqlBrowser.ParseResponse(response, "SRV", "red local"));
    }

    [Fact]
    public void Declared_length_longer_than_the_datagram_is_clamped()
    {
        byte[] response = Response("ServerName;SRV;InstanceName;SAGE;tcp;1500;;");
        response[1] = 0xFF;
        response[2] = 0xFF;
        Assert.Single(SqlBrowser.ParseResponse(response, "SRV", "red local"));
    }

    private static byte[] Response(string text)
    {
        byte[] body = Encoding.ASCII.GetBytes(text);
        byte[] response = new byte[3 + body.Length];
        response[0] = 0x05;
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(1), (ushort)body.Length);
        body.CopyTo(response, 3);
        return response;
    }
}
