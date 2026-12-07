using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace SageConnected.Agent.Cli;

/// <summary>Comprobación de permisos de administrador y relanzamiento con "runas".</summary>
[SupportedOSPlatform("windows")]
internal static class Elevation
{
    public static bool IsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Relanza este ejecutable con elevación (aviso UAC) y espera a que termine.</summary>
    /// <returns>Código de salida, o <c>null</c> si el usuario canceló el aviso.</returns>
    public static int? RelaunchElevated(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception)
        {
            return null; // El usuario rechazó el aviso de UAC.
        }
    }
}
