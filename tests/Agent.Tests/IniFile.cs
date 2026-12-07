using System.Text;

namespace SageConnected.Agent.Tests;

/// <summary>Lector mínimo de los ficheros de resultado para el instalador (INI en UTF-16).</summary>
internal static class IniFile
{
    public static Dictionary<string, Dictionary<string, string>> Read(string path)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        foreach (string raw in File.ReadAllLines(path, Encoding.Unicode))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                sections[line[1..^1]] = current;
            }
            else if (current is not null && line.IndexOf('=', StringComparison.Ordinal) is > 0 and int equals)
            {
                current[line[..equals]] = line[(equals + 1)..];
            }
        }

        return sections;
    }

    public static string? Get(string path, string section, string key) =>
        Read(path).TryGetValue(section, out Dictionary<string, string>? values) && values.TryGetValue(key, out string? value)
            ? value
            : null;
}
