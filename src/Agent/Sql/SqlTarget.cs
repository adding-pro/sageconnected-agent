using System.Globalization;

namespace SageConnected.Agent.Sql;

/// <summary>Destino SQL ya resuelto a host y puerto TCP. Es el único destino del agente.</summary>
/// <param name="Host">Nombre DNS o IP del servidor SQL.</param>
/// <param name="Port">Puerto TCP.</param>
/// <param name="Display">Texto para mostrar (por ejemplo "SERVIDOR\SAGE200").</param>
public sealed record SqlTarget(string Host, int Port, string Display)
{
    /// <summary>Forma "host:puerto" que se envía en el HELLO (solo informativa).</summary>
    public string HostPort => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

    public override string ToString() => Display == $"{Host},{Port}" ? HostPort : $"{Display} ({HostPort})";
}

/// <summary>Lo que escribe el usuario: host, host\instancia o host,puerto.</summary>
public sealed record SqlTargetSpec(string Host, string? Instance, int? Port)
{
    public const int DefaultPort = 1433;

    /// <summary>Texto original normalizado.</summary>
    public string Display =>
        Instance is null
            ? Port is null ? Host : $"{Host},{Port.Value.ToString(CultureInfo.InvariantCulture)}"
            : Port is null ? $"{Host}\\{Instance}" : $"{Host}\\{Instance},{Port.Value.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Interpreta "host", "host,puerto", "host:puerto", "host\instancia" o "host\instancia,puerto".
    /// "." y "(local)" equivalen a localhost.
    /// </summary>
    public static bool TryParse(string? input, out SqlTargetSpec? spec, out string? error)
    {
        spec = null;
        error = null;
        string text = (input ?? string.Empty).Trim();
        if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
        }

        if (text.Length == 0)
        {
            error = "Escriba el servidor SQL (por ejemplo SERVIDOR\\SAGE o 192.168.1.10,1433).";
            return false;
        }

        int? port = null;
        int separator = text.LastIndexOf(',');
        if (separator < 0 && text.Count(c => c == ':') == 1)
        {
            separator = text.IndexOf(':', StringComparison.Ordinal);
        }

        if (separator >= 0)
        {
            string portText = text[(separator + 1)..].Trim();
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed is < 1 or > 65535)
            {
                error = $"El puerto '{portText}' no es válido.";
                return false;
            }

            port = parsed;
            text = text[..separator].Trim();
        }

        string? instance = null;
        int slash = text.IndexOf('\\', StringComparison.Ordinal);
        if (slash >= 0)
        {
            instance = text[(slash + 1)..].Trim();
            text = text[..slash].Trim();
            if (instance.Length == 0 || instance.Length > 16 || instance.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '$' or '#')))
            {
                error = $"El nombre de instancia '{instance}' no es válido.";
                return false;
            }

            if (instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase))
            {
                instance = null; // Instancia por defecto.
            }
        }

        string host = text is "." or "(local)" or "(localdb)" ? "localhost" : text;
        if (host.Length == 0 || host.Length > 253 || host.Any(char.IsWhiteSpace))
        {
            error = $"El nombre de servidor '{host}' no es válido.";
            return false;
        }

        spec = new SqlTargetSpec(host, instance, port);
        return true;
    }
}
