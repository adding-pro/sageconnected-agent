using System.Text;

namespace SageConnected.Agent.Cli;

/// <summary>
/// Resultado de un comando para el instalador de Windows (opción --result). Es un fichero INI en UTF-16 con BOM:
/// el formato que Inno Setup lee con GetIniString (GetPrivateProfileStringW), incluidos los acentos.
/// Nunca contiene secretos: solo el resultado, los mensajes de error y datos que el usuario ya ve en pantalla.
/// </summary>
internal sealed class InstallerResult
{
    public const string MainSection = "result";

    private readonly List<(string Name, List<KeyValuePair<string, string>> Values)> _sections = [];

    private InstallerResult(bool ok, string? error)
    {
        Set(MainSection, "ok", ok ? "1" : "0");
        if (!string.IsNullOrWhiteSpace(error))
        {
            Set(MainSection, "error", error);
        }
    }

    public static InstallerResult Success() => new(ok: true, error: null);

    public static InstallerResult Failure(string error) => new(ok: false, error);

    public InstallerResult Set(string section, string key, string? value)
    {
        int index = _sections.FindIndex(s => s.Name == section);
        if (index < 0)
        {
            _sections.Add((section, []));
            index = _sections.Count - 1;
        }

        _sections[index].Values.Add(new KeyValuePair<string, string>(key, Clean(value)));
        return this;
    }

    public InstallerResult Set(string key, string? value) => Set(MainSection, key, value);

    /// <summary>Escribe el fichero si se pidió con --result; si no, no hace nada.</summary>
    public void WriteIfRequested(CommandLine args)
    {
        if (args.Get("--result") is { Length: > 0 } path)
        {
            Write(path);
        }
    }

    public void Write(string path)
    {
        var text = new StringBuilder();
        foreach ((string name, List<KeyValuePair<string, string>> values) in _sections)
        {
            text.Append('[').Append(name).Append("]\r\n");
            foreach ((string key, string value) in values)
            {
                text.Append(key).Append('=').Append(value).Append("\r\n");
            }

            text.Append("\r\n");
        }

        File.WriteAllText(path, text.ToString(), Encoding.Unicode);
    }

    /// <summary>Una sola línea, sin caracteres de control ni comillas en los extremos (las quitaría el lector de INI).</summary>
    internal static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString().Trim().Trim('"', '\'').Trim();
    }
}
