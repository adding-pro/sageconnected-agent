using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace SageConnected.Agent.Service;

/// <summary>
/// Alta, baja, arranque y parada del servicio de Windows "SageConnectedAgent". Usa sc.exe del
/// sistema para que cada operación sea transparente y fácil de reproducir a mano.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServiceManager
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Estado del servicio, o <c>null</c> si no está instalado.</summary>
    public static ServiceControllerStatus? GetStatus()
    {
        try
        {
            using var controller = new ServiceController(AgentInfo.ServiceName);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsInstalled => GetStatus() is not null;

    /// <summary>
    /// Registra el servicio: inicio automático retrasado, cuenta virtual NT SERVICE\SageConnectedAgent
    /// (sin permisos en SQL: solo reenvía TCP) y reinicio automático si falla.
    /// </summary>
    public static void Install(string executablePath, bool insecureDev)
    {
        string binPath = $"\"{executablePath}\" service" + (insecureDev ? " --insecure-dev" : string.Empty);
        RunSc("create", AgentInfo.ServiceName, "binPath=", binPath, "start=", "delayed-auto",
            "obj=", AgentInfo.ServiceAccount, "DisplayName=", AgentInfo.ServiceDisplayName);
        RunSc("description", AgentInfo.ServiceName, AgentInfo.ServiceDescription);
        // Recuperación: reiniciar a los 5 s, 10 s y 60 s; el contador se reinicia cada día.
        RunSc("failure", AgentInfo.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/10000/restart/60000");
        // También aplicar la recuperación cuando el servicio se detiene con un código de error (actualizaciones).
        RunSc("failureflag", AgentInfo.ServiceName, "1");
        RunSc("sidtype", AgentInfo.ServiceName, "unrestricted");
    }

    public static void Uninstall()
    {
        Stop();
        RunSc("delete", AgentInfo.ServiceName);
    }

    public static void Start()
    {
        using var controller = new ServiceController(AgentInfo.ServiceName);
        if (controller.Status != ServiceControllerStatus.Running)
        {
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, StatusTimeout);
        }
    }

    public static void Stop()
    {
        using var controller = new ServiceController(AgentInfo.ServiceName);
        if (controller.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
        {
            controller.Stop();
        }

        controller.WaitForStatus(ServiceControllerStatus.Stopped, StatusTimeout);
    }

    public static string Describe(ServiceControllerStatus? status) => status switch
    {
        null => "no instalado",
        ServiceControllerStatus.Running => "en ejecución",
        ServiceControllerStatus.Stopped => "detenido",
        ServiceControllerStatus.StartPending => "iniciándose",
        ServiceControllerStatus.StopPending => "deteniéndose",
        ServiceControllerStatus.Paused => "en pausa",
        _ => status.ToString()!,
    };

    private static void RunSc(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("No se pudo ejecutar sc.exe.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe {arguments[0]} falló (código {process.ExitCode}): {output.Trim()}");
        }
    }
}
