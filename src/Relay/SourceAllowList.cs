using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace SageConnected.Relay;

/// <summary>
/// Lista de orígenes permitidos (IPs sueltas o redes CIDR). Se usa para aislar a cada cliente:
/// solo el contenedor SageConnected de ese cliente puede conectar a su puerto de túnel.
/// </summary>
public sealed class SourceAllowList
{
    private readonly System.Net.IPNetwork[] _networks;

    private SourceAllowList(System.Net.IPNetwork[] networks, IReadOnlyList<string> entries)
    {
        _networks = networks;
        Entries = entries;
    }

    /// <summary>Entradas normalizadas (por ejemplo "172.30.0.21/32").</summary>
    public IReadOnlyList<string> Entries { get; }

    public static bool TryParse(
        IEnumerable<string>? entries,
        [NotNullWhen(true)] out SourceAllowList? list,
        [NotNullWhen(false)] out string? error)
    {
        list = null;
        var networks = new List<System.Net.IPNetwork>();
        foreach (string raw in entries ?? [])
        {
            string entry = raw.Trim();
            if (!TryParseEntry(entry, out System.Net.IPNetwork network))
            {
                error = $"'{entry}' no es una IP ni una red CIDR válida (use por ejemplo 172.30.0.21 o 172.30.0.0/28).";
                return false;
            }

            if (network.PrefixLength == 0)
            {
                error = $"'{entry}' permitiría cualquier origen: no está permitido.";
                return false;
            }

            networks.Add(network);
        }

        error = null;
        list = new SourceAllowList([.. networks], networks.Select(n => n.ToString()).ToArray());
        return true;
    }

    /// <summary>Indica si la dirección está permitida (las IPv4 mapeadas en IPv6 se tratan como IPv4).</summary>
    public bool Contains(IPAddress address)
    {
        IPAddress normalized = Normalize(address);
        foreach (System.Net.IPNetwork network in _networks)
        {
            if (network.Contains(normalized))
            {
                return true;
            }
        }

        return false;
    }

    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool TryParseEntry(string entry, out System.Net.IPNetwork network)
    {
        if (entry.Contains('/', StringComparison.Ordinal))
        {
            return System.Net.IPNetwork.TryParse(entry, out network);
        }

        if (IPAddress.TryParse(entry, out IPAddress? address))
        {
            address = Normalize(address);
            network = new System.Net.IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
            return true;
        }

        network = default;
        return false;
    }
}
