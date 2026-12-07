using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SageConnected.Agent.Sql;

/// <summary>Instancias de SQL Server instaladas en este equipo, leídas del registro (solo lectura).</summary>
[SupportedOSPlatform("windows")]
public static class LocalSqlInstances
{
    private const string RootKey = @"SOFTWARE\Microsoft\Microsoft SQL Server";

    public static IReadOnlyList<SqlInstanceInfo> Detect()
    {
        var result = new List<SqlInstanceInfo>();
        try
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? names = hklm.OpenSubKey($@"{RootKey}\Instance Names\SQL");
            if (names is null)
            {
                return result;
            }

            foreach (string instanceName in names.GetValueNames())
            {
                if (names.GetValue(instanceName) is not string instanceId)
                {
                    continue;
                }

                using RegistryKey? tcp = hklm.OpenSubKey($@"{RootKey}\{instanceId}\MSSQLServer\SuperSocketNetLib\Tcp");
                using RegistryKey? ipAll = tcp?.OpenSubKey("IPAll");
                using RegistryKey? setup = hklm.OpenSubKey($@"{RootKey}\{instanceId}\Setup");

                bool tcpEnabled = tcp?.GetValue("Enabled") is int enabled && enabled == 1;
                int? port = tcpEnabled ? ReadPort(ipAll, "TcpPort") ?? ReadPort(ipAll, "TcpDynamicPorts") : null;
                string? version = setup?.GetValue("Version") as string;
                string? edition = setup?.GetValue("Edition") as string;

                result.Add(new SqlInstanceInfo(
                    "localhost",
                    instanceName.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? null : instanceName,
                    port,
                    edition is null ? version : $"{version} {edition}",
                    tcpEnabled ? "registro" : "registro (TCP deshabilitado)"));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Sin permisos de lectura: se seguirá con SQL Browser o la introducción manual.
        }

        return result;
    }

    private static int? ReadPort(RegistryKey? key, string name)
    {
        // Puede contener varios puertos separados por comas: se toma el primero.
        string? value = (key?.GetValue(name) as string)?.Split(',')[0].Trim();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port > 0 ? port : null;
    }
}
