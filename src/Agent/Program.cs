using SageConnected.Agent;
using SageConnected.Agent.Cli;
using SageConnected.Agent.Config;
using SageConnected.Agent.Enrollment;

// Punto de entrada: un único ejecutable para el asistente, los comandos y el servicio.
ConsoleUi.Init();
CommandLine command = CommandLine.Parse(args);
if (command.Errors.Count > 0)
{
    foreach (string error in command.Errors)
    {
        ConsoleUi.Error(error);
    }

    return ExitCodes.Usage;
}

if (command.Command is "--version" or "-v" or "version")
{
    Console.WriteLine(AgentInfo.VersionText);
    return ExitCodes.Ok;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("SageConnected Agent solo funciona en Windows.");
    return ExitCodes.Error;
}

AgentPaths paths = AgentPaths.Default;
bool insecureDev = command.Has("--insecure-dev");
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (command.Command is not ("run" or "service"))
    {
        e.Cancel = true;
        cancellation.Cancel();
    }
};

try
{
    switch (command.Command)
    {
        case "service":
            return await AgentCommands.RunHostAsync(paths, insecureDev, asService: true);
        case "run":
            return await AgentCommands.RunHostAsync(paths, insecureDev, asService: false);
        case "status":
            return AgentCommands.Status(paths);
        case "--help" or "-h" or "/?" or "help":
            AgentCommands.PrintHelp();
            return ExitCodes.Ok;
        case "" or "setup":
            return await RunWizardAsync(command, paths, cancellation.Token);
        case "detect-sql":
            return await InstallerCommands.DetectSqlAsync(command, cancellation.Token);
        case "check-code":
            return await InstallerCommands.CheckCodeAsync(command, insecureDev, cancellation.Token);
        case "check-sql":
            return await InstallerCommands.CheckSqlAsync(command, cancellation.Token);
        case "install" or "uninstall" or "start" or "stop" or "test":
            if (!Elevation.IsAdministrator())
            {
                ConsoleUi.Error($"El comando '{command.Command}' necesita permisos de administrador.");
                ConsoleUi.Info("Abra \"Símbolo del sistema\" o PowerShell con \"Ejecutar como administrador\" y repita el comando.");
                return ExitCodes.NotAdmin;
            }

            return command.Command switch
            {
                "install" when command.Has("--start") => InstallerCommands.InstallAndStart(command, paths, insecureDev),
                "install" => AgentCommands.Install(paths, insecureDev),
                "uninstall" => AgentCommands.Uninstall(paths, command.Has("--purge")),
                "start" => AgentCommands.StartService(),
                "stop" => AgentCommands.StopService(),
                _ => await AgentCommands.TestAsync(paths, insecureDev, cancellation.Token),
            };
        default:
            ConsoleUi.Error($"Comando desconocido: {command.Command}");
            AgentCommands.PrintHelp();
            return ExitCodes.Usage;
    }
}
catch (OperationCanceledException)
{
    ConsoleUi.Warning("Operación cancelada.");
    return ExitCodes.Error;
}
catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ConfigException
                               or EnrollmentException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException
                               or Tunnel.Protocol.ProtocolException or SageConnected.Agent.Tunnel.RelayRejectedException
                               or System.ServiceProcess.TimeoutException)
{
    ConsoleUi.Error(ex.Message);
    return ExitCodes.Error;
}

// El asistente necesita administrador: si no lo es, se relanza con "runas" (aviso de UAC).
static async Task<int> RunWizardAsync(CommandLine command, AgentPaths paths, CancellationToken cancellationToken)
{
    bool pause = string.IsNullOrEmpty(command.Command) || command.Has("--pause");
    if (!Elevation.IsAdministrator())
    {
        ConsoleUi.Info("El asistente necesita permisos de administrador. Se abrirá una ventana nueva (acepte el aviso de Windows).");
        List<string> arguments = [.. command.ToArguments()];
        if (pause && !command.Has("--pause"))
        {
            arguments.Add("--pause");
        }

        int? exitCode = Elevation.RelaunchElevated(arguments);
        if (exitCode is null)
        {
            ConsoleUi.Error("No se concedieron permisos de administrador. No se ha hecho ningún cambio.");
            if (pause)
            {
                ConsoleUi.Pause();
            }

            return ExitCodes.NotAdmin;
        }

        return exitCode.Value;
    }

    int result;
    string? error = null;
    var wizard = new SetupWizard(command, paths);
    try
    {
        result = await wizard.RunAsync(cancellationToken);
    }
    catch (Exception ex) when (ex is EnrollmentException or ConfigException or InvalidOperationException or IOException
                                   or UnauthorizedAccessException or System.Net.Http.HttpRequestException
                                   or System.Net.WebSockets.WebSocketException or Tunnel.Protocol.ProtocolException
                                   or SageConnected.Agent.Tunnel.RelayRejectedException or System.ServiceProcess.TimeoutException)
    {
        ConsoleUi.Error(ex.Message);
        error = ex.Message;
        result = ExitCodes.Error;
    }

    // Para el instalador de Windows: resultado del alta (sin secretos).
    InstallerResult outcome = result == ExitCodes.Ok
        ? InstallerResult.Success()
        : InstallerResult.Failure(error ?? "El asistente no completó el alta.");
    outcome.Set("agentId", wizard.AgentId)
        .Set("displayName", wizard.DisplayName)
        .Set("service", wizard.ServiceState)
        .WriteIfRequested(command);

    if (pause)
    {
        ConsoleUi.Pause();
    }

    return result;
}
