// Comparativa de latencia: SQL Server directo frente al mismo servidor a través del túnel.
//
//   SageConnectedBench --direct "<cadena directa>" --tunnel "<cadena por el relay>" [-n 200]
//
// Para cada cadena mide: apertura de conexión (sin pool), N "SELECT 1" seguidos y N consultas de
// 100 filas leídas por completo. Solo se muestra el servidor de cada cadena, nunca la cadena entera.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

const string SmallQuery = "SELECT 1";
const string HundredRowsQuery = "SELECT TOP (100) o.object_id, o.name, o.type_desc, o.create_date, o.modify_date FROM sys.all_objects AS o ORDER BY o.object_id";

Console.OutputEncoding = Encoding.UTF8;

string? direct = null;
string? tunnel = null;
int iterations = 200;
for (int i = 0; i < args.Length; i++)
{
    string? value = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--direct" when value is not null:
            direct = value;
            i++;
            break;
        case "--tunnel" when value is not null:
            tunnel = value;
            i++;
            break;
        case "-n" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0:
            iterations = n;
            i++;
            break;
        default:
            Console.Error.WriteLine($"Argumento no válido: {args[i]}");
            return Usage();
    }
}

if (direct is null && tunnel is null)
{
    return Usage();
}

var results = new List<(string Label, Measurement Open, Measurement Small, Measurement Rows)>();
foreach ((string label, string? connectionString) in new[] { ("directo", direct), ("túnel", tunnel) })
{
    if (connectionString is null)
    {
        continue;
    }

    var builder = new SqlConnectionStringBuilder(connectionString);
    Console.WriteLine($"[{label}] servidor {builder.DataSource}: {iterations} iteraciones...");
    try
    {
        results.Add((label,
            await MeasureOpenAsync(connectionString, Math.Min(iterations, 20)).ConfigureAwait(false),
            await MeasureQueryAsync(connectionString, SmallQuery, iterations).ConfigureAwait(false),
            await MeasureQueryAsync(connectionString, HundredRowsQuery, iterations).ConfigureAwait(false)));
    }
    catch (SqlException ex)
    {
        Console.Error.WriteLine($"[{label}] error de SQL Server: {ex.Message}");
        return 1;
    }
}

Console.WriteLine();
Console.WriteLine($"{"Prueba",-32} {"media",9} {"mín",9} {"máx",9} {"p95",9}   (ms)");
foreach ((string label, Measurement open, Measurement small, Measurement rows) in results)
{
    Print($"{label}: abrir conexión", open);
    Print($"{label}: SELECT 1", small);
    Print($"{label}: 100 filas", rows);
}

if (results.Count == 2)
{
    Console.WriteLine();
    Console.WriteLine("Sobrecoste medio del túnel:");
    Console.WriteLine(Invariant($"  abrir conexión: {results[1].Open.Average - results[0].Open.Average,8:F2} ms"));
    Console.WriteLine(Invariant($"  SELECT 1:       {results[1].Small.Average - results[0].Small.Average,8:F2} ms"));
    Console.WriteLine(Invariant($"  100 filas:      {results[1].Rows.Average - results[0].Rows.Average,8:F2} ms"));
}

return 0;

static int Usage()
{
    Console.WriteLine("""
        SageConnected Bench: latencia de SQL Server directa frente a la del túnel.

        Uso:
          SageConnectedBench --direct "<cadena de conexión>" --tunnel "<cadena de conexión>" [-n 200]

        Ejemplo:
          SageConnectedBench --direct "Server=SERVIDOR\SAGE;User Id=lectura;Password=...;TrustServerCertificate=True"
                             --tunnel "Server=172.30.0.10,20001;User Id=lectura;Password=...;TrustServerCertificate=True"
        """);
    return 2;
}

static async Task<Measurement> MeasureOpenAsync(string connectionString, int count)
{
    var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
    var samples = new List<double>(count);
    for (int i = 0; i < count; i++)
    {
        long start = Stopwatch.GetTimestamp();
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    return Measurement.From(samples);
}

static async Task<Measurement> MeasureQueryAsync(string connectionString, string sql, int count)
{
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync().ConfigureAwait(false);
    await using var command = new SqlCommand(sql, connection);

    // Calentamiento: plan en caché y primera ida y vuelta fuera de la medida.
    await ReadAllAsync(command).ConfigureAwait(false);

    var samples = new List<double>(count);
    for (int i = 0; i < count; i++)
    {
        long start = Stopwatch.GetTimestamp();
        await ReadAllAsync(command).ConfigureAwait(false);
        samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    return Measurement.From(samples);
}

static async Task ReadAllAsync(SqlCommand command)
{
    await using SqlDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
    object[] values = new object[reader.FieldCount];
    while (await reader.ReadAsync().ConfigureAwait(false))
    {
        reader.GetValues(values);
    }
}

static void Print(string name, Measurement m) =>
    Console.WriteLine(Invariant($"{name,-32} {m.Average,9:F2} {m.Min,9:F2} {m.Max,9:F2} {m.P95,9:F2}"));

static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

internal sealed record Measurement(double Average, double Min, double Max, double P95)
{
    public static Measurement From(List<double> samples)
    {
        samples.Sort();
        int p95 = Math.Clamp((int)Math.Ceiling(samples.Count * 0.95) - 1, 0, samples.Count - 1);
        return new Measurement(samples.Average(), samples[0], samples[^1], samples[p95]);
    }
}
