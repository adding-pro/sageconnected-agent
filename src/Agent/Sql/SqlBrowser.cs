using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SageConnected.Agent.Sql;

/// <summary>Instancia de SQL Server encontrada en el registro o mediante el servicio SQL Browser.</summary>
public sealed record SqlInstanceInfo(string Host, string? Instance, int? TcpPort, string? Version, string Source)
{
    public string Display => Instance is null ? Host : $"{Host}\\{Instance}";
}

/// <summary>
/// Cliente mínimo del protocolo SQL Server Resolution Protocol (MS-SQLR, UDP 1434): el mismo que usan
/// SSMS y sqlcmd para listar instancias y averiguar el puerto TCP de una instancia con nombre.
/// </summary>
public static class SqlBrowser
{
    public const int Port = 1434;

    private const byte ClntBcastEx = 0x02;
    private const byte ClntUcastEx = 0x03;
    private const byte ClntUcastInst = 0x04;
    private const byte SvrResp = 0x05;

    /// <summary>Resuelve el puerto TCP de una instancia con nombre preguntando a SQL Browser del servidor.</summary>
    public static async Task<int?> ResolveInstancePortAsync(string host, string instance, TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte[] request = [ClntUcastInst, .. Encoding.ASCII.GetBytes(instance), 0x00];
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        foreach (IPAddress address in addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork))
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            await udp.SendAsync(request, new IPEndPoint(address, Port), cancellationToken).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                UdpReceiveResult response = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                SqlInstanceInfo? info = ParseResponse(response.Buffer, host, "SQL Browser")
                    .FirstOrDefault(i => string.Equals(i.Instance, instance, StringComparison.OrdinalIgnoreCase));
                if (info?.TcpPort is { } port)
                {
                    return port;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Sin respuesta de esta dirección: se prueba la siguiente.
            }
        }

        return null;
    }

    /// <summary>
    /// Busca instancias en este equipo (unicast a 127.0.0.1) y en la red local (difusión), como hace
    /// "sqlcmd -L". Devuelve lo recibido durante <paramref name="listenTime"/>.
    /// </summary>
    public static async Task<IReadOnlyList<SqlInstanceInfo>> DiscoverAsync(TimeSpan listenTime, CancellationToken cancellationToken)
    {
        var found = new List<SqlInstanceInfo>();
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        try
        {
            await udp.SendAsync(new ReadOnlyMemory<byte>([ClntUcastEx]), new IPEndPoint(IPAddress.Loopback, Port), cancellationToken).ConfigureAwait(false);
            await udp.SendAsync(new ReadOnlyMemory<byte>([ClntBcastEx]), new IPEndPoint(IPAddress.Broadcast, Port), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return found; // Sin red o difusión bloqueada.
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(listenTime);
        try
        {
            while (true)
            {
                UdpReceiveResult response = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                string host = IPAddress.IsLoopback(response.RemoteEndPoint.Address) ? "localhost" : response.RemoteEndPoint.Address.ToString();
                found.AddRange(ParseResponse(response.Buffer, host, "SQL Browser"));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Fin del tiempo de escucha.
        }
        catch (SocketException)
        {
            // Respuesta ICMP "puerto inaccesible" en loopback: no hay SQL Browser local.
        }

        return found;
    }

    /// <summary>
    /// Interpreta SVR_RESP: 0x05, longitud (2 bytes LE) y registros
    /// "ServerName;X;InstanceName;Y;IsClustered;No;Version;Z;tcp;1433;;".
    /// </summary>
    public static IReadOnlyList<SqlInstanceInfo> ParseResponse(byte[] buffer, string host, string source)
    {
        if (buffer.Length < 3 || buffer[0] != SvrResp)
        {
            return [];
        }

        int length = Math.Min(buffer[1] | (buffer[2] << 8), buffer.Length - 3);
        string text = Encoding.ASCII.GetString(buffer, 3, length);
        var result = new List<SqlInstanceInfo>();
        foreach (string record in text.Split(";;", StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = record.Split(';');
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i + 1 < parts.Length; i += 2)
            {
                values[parts[i]] = parts[i + 1];
            }

            if (!values.TryGetValue("InstanceName", out string? instance))
            {
                continue;
            }

            int? port = values.TryGetValue("tcp", out string? tcp) &&
                        int.TryParse(tcp, NumberStyles.None, CultureInfo.InvariantCulture, out int p) ? p : null;
            result.Add(new SqlInstanceInfo(
                host,
                instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? null : instance,
                port,
                values.GetValueOrDefault("Version"),
                source));
        }

        return result;
    }
}
