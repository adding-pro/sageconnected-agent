using System.Text;

namespace SageConnected.Agent.Cli;

/// <summary>Utilidades de consola para el asistente y los comandos (textos en español).</summary>
internal static class ConsoleUi
{
    public static void Init()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.InputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // Sin consola (por ejemplo, como servicio).
        }
    }

    public static void Title(string text)
    {
        Console.WriteLine();
        WriteColored(ConsoleColor.Cyan, text);
        WriteColored(ConsoleColor.Cyan, new string('═', Math.Min(text.Length, 70)));
    }

    public static void Step(int number, int total, string text)
    {
        Console.WriteLine();
        WriteColored(ConsoleColor.Cyan, $"[{number}/{total}] {text}");
    }

    public static void Info(string text) => Console.WriteLine($"  {text}");

    public static void Success(string text) => WriteColored(ConsoleColor.Green, $"  ✔ {text}");

    public static void Warning(string text) => WriteColored(ConsoleColor.Yellow, $"  ⚠ {text}");

    public static void Error(string text) => WriteColored(ConsoleColor.Red, $"  ✖ {text}");

    public static void Field(string label, string? value) => Console.WriteLine($"  {label,-28} {value ?? "-"}");

    /// <summary>Pregunta un texto. Con valor por defecto, Intro lo acepta.</summary>
    public static string Ask(string prompt, string? defaultValue = null)
    {
        while (true)
        {
            Console.Write(defaultValue is null ? $"  {prompt}: " : $"  {prompt} [{defaultValue}]: ");
            string? line = Console.ReadLine();
            if (line is null)
            {
                throw new OperationCanceledException("Entrada cerrada.");
            }

            line = line.Trim();
            if (line.Length > 0)
            {
                return line;
            }

            if (defaultValue is not null)
            {
                return defaultValue;
            }
        }
    }

    /// <summary>Pregunta sí/no (s/n).</summary>
    public static bool Confirm(string prompt, bool defaultYes)
    {
        string answer = Ask($"{prompt} ({(defaultYes ? "S/n" : "s/N")})", defaultYes ? "s" : "n");
        return answer.StartsWith('s') || answer.StartsWith('S') || answer.StartsWith('y') || answer.StartsWith('Y');
    }

    public static void Pause()
    {
        Console.WriteLine();
        Console.Write("  Pulse Intro para cerrar esta ventana...");
        Console.ReadLine();
    }

    private static void WriteColored(ConsoleColor color, string text)
    {
        ConsoleColor previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ForegroundColor = previous;
    }
}
