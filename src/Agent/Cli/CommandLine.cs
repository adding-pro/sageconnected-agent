namespace SageConnected.Agent.Cli;

/// <summary>Argumentos de línea de comandos: un comando y opciones --nombre [valor].</summary>
internal sealed class CommandLine
{
    private static readonly HashSet<string> OptionsWithValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "--code", "--relay", "--target", "--proxy", "--result",
    };

    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);

    private CommandLine(string command)
    {
        Command = command;
    }

    /// <summary>Comando en minúsculas ("" si no se indicó ninguno).</summary>
    public string Command { get; }

    public List<string> Errors { get; } = [];

    public static CommandLine Parse(string[] args)
    {
        int index = 0;
        string command = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[index++].ToLowerInvariant() : string.Empty;
        if (args.Length > 0 && args[0] is "--version" or "-v" or "--help" or "-h" or "/?")
        {
            command = args[0];
            index = 1;
        }

        var result = new CommandLine(command);
        for (; index < args.Length; index++)
        {
            string arg = args[index];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                result.Errors.Add($"Argumento no reconocido: {arg}");
                continue;
            }

            if (OptionsWithValue.Contains(arg))
            {
                if (index + 1 >= args.Length)
                {
                    result.Errors.Add($"Falta el valor de {arg}.");
                    continue;
                }

                result._options[arg] = args[++index];
            }
            else
            {
                result._options[arg] = null;
            }
        }

        return result;
    }

    public bool Has(string flag) => _options.ContainsKey(flag);

    public string? Get(string option) => _options.GetValueOrDefault(option);

    /// <summary>Argumentos para relanzar el proceso con elevación conservando las opciones.</summary>
    public IEnumerable<string> ToArguments()
    {
        yield return string.IsNullOrEmpty(Command) ? "setup" : Command;
        foreach ((string key, string? value) in _options)
        {
            yield return key;
            if (value is not null)
            {
                yield return value;
            }
        }
    }
}
