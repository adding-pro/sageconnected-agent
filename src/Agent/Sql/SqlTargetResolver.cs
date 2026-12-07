using System.Runtime.Versioning;

namespace SageConnected.Agent.Sql;

/// <summary>Resultado de convertir lo que escribe el usuario en un destino SQL con puerto TCP.</summary>
/// <param name="Target">Destino con puerto, o null si hubo un error.</param>
/// <param name="Error">Motivo del error, en español.</param>
/// <param name="ResolvedInstance">Instancia con nombre cuyo puerto se preguntó a SQL Browser, si fue el caso.</param>
public sealed record SqlTargetResolution(SqlTarget? Target, string? Error, string? ResolvedInstance = null);

/// <summary>Interpreta SERVIDOR, SERVIDOR,PUERTO o SERVIDOR\INSTANCIA y averigua el puerto si hace falta.</summary>
public static class SqlTargetResolver
{
    public static readonly TimeSpan BrowserTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Texto que se puede pasar a --target para conectar con esta instancia: con el puerto si se conoce
    /// (así no depende de SQL Browser), o SERVIDOR\INSTANCIA si no.
    /// </summary>
    public static string TargetText(SqlInstanceInfo instance) =>
        instance.TcpPort is { } port ? new SqlTargetSpec(instance.Host, instance.Instance, port).Display : instance.Display;

    public static async Task<SqlTargetResolution> ResolveAsync(string? input, TimeSpan browserTimeout, CancellationToken cancellationToken)
    {
        if (!SqlTargetSpec.TryParse(input, out SqlTargetSpec? spec, out string? error))
        {
            return new SqlTargetResolution(null, error);
        }

        if (spec!.Port is { } explicitPort)
        {
            return new SqlTargetResolution(new SqlTarget(spec.Host, explicitPort, spec.Display), null);
        }

        if (spec.Instance is null)
        {
            return new SqlTargetResolution(new SqlTarget(spec.Host, SqlTargetSpec.DefaultPort, spec.Display), null);
        }

        int? resolved = await SqlBrowser.ResolveInstancePortAsync(spec.Host, spec.Instance, browserTimeout, cancellationToken)
            .ConfigureAwait(false);
        return resolved is null
            ? new SqlTargetResolution(
                null,
                $"No se pudo averiguar el puerto de la instancia {spec.Instance} (¿servicio SQL Browser detenido o UDP 1434 bloqueado?). " +
                "Indique el puerto TCP directamente, por ejemplo SERVIDOR,1433.",
                spec.Instance)
            : new SqlTargetResolution(new SqlTarget(spec.Host, resolved.Value, spec.Display), null, spec.Instance);
    }
}

/// <summary>Instancias de SQL Server de este equipo (registro) y de la red (SQL Browser), sin duplicados.</summary>
[SupportedOSPlatform("windows")]
public static class SqlInstanceDiscovery
{
    public static async Task<List<SqlInstanceInfo>> DetectAsync(CancellationToken cancellationToken)
    {
        var result = new List<SqlInstanceInfo>(LocalSqlInstances.Detect());
        IReadOnlyList<SqlInstanceInfo> network = await SqlBrowser.DiscoverAsync(TimeSpan.FromSeconds(2), cancellationToken)
            .ConfigureAwait(false);
        foreach (SqlInstanceInfo instance in network)
        {
            bool duplicate = result.Any(r =>
                string.Equals(r.Instance, instance.Instance, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(r.Host, instance.Host, StringComparison.OrdinalIgnoreCase) || instance.Host == "localhost"));
            if (!duplicate)
            {
                result.Add(instance);
            }
        }

        return result;
    }
}
