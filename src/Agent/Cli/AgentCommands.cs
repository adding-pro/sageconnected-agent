using System.Globalization;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using SageConnected.Agent.Config;
using SageConnected.Agent.Hosting;
using SageConnected.Agent.Service;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tunnel;
using Tunnel.Protocol;

namespace SageConnected.Agent.Cli;

/// <summary>Comandos de la línea de comandos (excepto el asistente).</summary>
[SupportedOSPlatform("windows")]
internal static class AgentCommands
{
    public const int ExitOk = ExitCodes.Ok;
    public const int ExitError = ExitCodes.Error;
    public const int ExitUsage = ExitCodes.Usage;
    public const int ExitNotAdmin = ExitCodes.NotAdmin;

    public static void PrintVersion()
    {
        Console.WriteLine($"SageConnected Agent {AgentInfo.VersionText}");
        Console.WriteLine("Copyright (c) Adding. Licencia MIT. Código fuente auditable publicado en GitHub.");
    }

    public static void PrintHelp()
    {
        PrintVersion();
        Console.WriteLine();
        Console.WriteLine("Uso: SageConnectedAgent.exe [comando] [opciones]");
        Console.WriteLine();
        Console.WriteLine("  (sin comando)  Abre el asistente de instalación.");
        Console.WriteLine("  setup          Asistente: código de alta, servidor SQL, prueba e instalación del servicio.");
        Console.WriteLine("                   --code SCON-XXXX-XXXX-XXXX[@servidor]  --relay servidor  --target SERVIDOR\\INSTANCIA");
        Console.WriteLine("                   --proxy http://proxy:8080  --no-service  --yes (sin preguntas)");
        Console.WriteLine("  install        Registra el servicio de Windows (requiere configuración previa).");
        Console.WriteLine("  uninstall      Elimina el servicio. Con --purge borra también la configuración (no los logs).");
        Console.WriteLine("  start | stop   Inicia o detiene el servicio.");
        Console.WriteLine("  status         Estado del servicio, de la conexión y del servidor SQL (no requiere administrador).");
        Console.WriteLine("  test           Comprueba el servidor SQL (TCP + PRELOGIN) y la conexión con el relay.");
        Console.WriteLine("  run            Ejecuta el agente en esta consola (depuración). Ctrl+C para parar.");
        Console.WriteLine("  --version      Muestra la versión.");
        Console.WriteLine();
        Console.WriteLine("  --insecure-dev Solo pruebas locales: admite http y no valida el certificado TLS del relay.");
        Console.WriteLine();
        Console.WriteLine("Comandos que usa el instalador (SageConnectedAgent-Setup.exe); con --result FICHERO escriben el resultado en un INI:");
        Console.WriteLine("  detect-sql                       Lista las instancias de SQL Server encontradas.");
        Console.WriteLine("  check-code --code ... [--proxy]  Comprueba el código de alta y la conexión con el relay (no lo usa).");
        Console.WriteLine("  check-sql --target ...           Comprueba que el servidor SQL responde.");
        Console.WriteLine("  install --start                  Registra el servicio si hace falta, lo inicia y espera a que conecte.");
        Console.WriteLine("  setup --yes --no-service --result FICHERO   Alta sin preguntas, sin instalar el servicio.");
    }

    public static int Status(AgentPaths paths)
    {
        ConsoleUi.Title($"SageConnected Agent {AgentInfo.VersionText} — estado");
        ServiceControllerStatus? service = ServiceManager.GetStatus();
        ConsoleUi.Field("Servicio:", ServiceManager.Describe(service));
        ConsoleUi.Field("Configuración:", File.Exists(paths.ConfigFile) ? paths.ConfigFile : "no configurado (ejecute el asistente)");

        AgentRuntimeState? state = AgentStateTracker.Read(paths.StateFile);
        if (state is null)
        {
            ConsoleUi.Field("Conexión con el relay:", "sin datos (el servicio aún no se ha ejecutado)");
        }
        else
        {
            bool running = service == ServiceControllerStatus.Running;
            string connection = running ? state.Connection : $"{state.Connection} (último estado conocido; el servicio no está en marcha)";
            ConsoleUi.Field("Conexión con el relay:", connection);
            if (state.ConnectedSince is { } since && running)
            {
                ConsoleUi.Field("Conectado desde:", since.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture));
            }

            ConsoleUi.Field("Empresa:", state.DisplayName);
            ConsoleUi.Field("Relay:", state.RelayUrl);
            ConsoleUi.Field("Servidor SQL (destino):", state.Target);
            ConsoleUi.Field("Última comprobación SQL:", Describe(state.LastSqlCheck));
            ConsoleUi.Field("Conexiones activas:", running ? state.ActiveStreams.ToString(CultureInfo.InvariantCulture) : "0");
            ConsoleUi.Field("Conexiones desde el arranque:", state.TotalStreams.ToString(CultureInfo.InvariantCulture));
            ConsoleUi.Field("Último error:", state.LastError is null ? "-" :
                $"{state.LastError} ({state.LastErrorAt?.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)})");
            ConsoleUi.Field("Versión del servicio:", state.Version);
            if (Version.TryParse(state.LatestAgentVersion, out Version? latest) && latest > AgentInfo.Version)
            {
                ConsoleUi.Field("Versión más reciente:", state.LatestAgentVersion);
            }
        }

        ConsoleUi.Field("Logs:", paths.LogDirectory);
        return service is null ? ExitError : ExitOk;
    }

    public static async Task<int> TestAsync(AgentPaths paths, bool insecureDev, CancellationToken cancellationToken)
    {
        ConsoleUi.Title("Prueba del agente");
        if (!TryLoad(paths, insecureDev, out AgentRuntimeSettings? settings))
        {
            return ExitError;
        }

        ConsoleUi.Info($"Servidor SQL: {settings!.Target}");
        SqlProbeResult probe = await SqlServerProbe.CheckAsync(settings.Target, settings.ConnectTimeout, cancellationToken);
        if (probe.Ok)
        {
            ConsoleUi.Success($"{probe.Detail} ({probe.Elapsed.TotalMilliseconds:F0} ms)");
        }
        else
        {
            ConsoleUi.Error(probe.Detail);
        }

        ConsoleUi.Info($"Relay: {settings.RelayUrl}");
        AgentRuntimeState? state = AgentStateTracker.Read(paths.StateFile);
        if (ServiceManager.GetStatus() == ServiceControllerStatus.Running && state?.Connection == "conectado")
        {
            // Una segunda conexión sustituiría a la del servicio y cortaría las consultas en curso.
            ConsoleUi.Success($"El servicio está conectado como «{state.DisplayName}» (no se abre una segunda conexión para no interrumpirlo).");
            return probe.Ok ? ExitOk : ExitError;
        }

        try
        {
            var hello = new HelloMessage(
                ProtocolConstants.ProtocolMajor, ProtocolConstants.ProtocolMinor, settings.AgentId, AgentInfo.VersionText,
                Environment.MachineName, AgentInfo.OsDescription, settings.Target.HostPort, probe.ToCheckResult(DateTimeOffset.UtcNow));
            await using RelayConnection connection = await RelayConnector.ConnectAsync(settings, hello, cancellationToken);
            await connection.Channel.CloseAsync("prueba completada", cancellationToken);
            ConsoleUi.Success($"HELLO correcto. Empresa: «{connection.Ack.DisplayName}». Hora del servidor: {connection.Ack.ServerTime.ToLocalTime():HH:mm:ss}.");
            return probe.Ok ? ExitOk : ExitError;
        }
        catch (RelayRejectedException ex)
        {
            ConsoleUi.Error($"{ex.Message} {(ReconnectBackoff.ForRejection(ex.StatusCode) == ReconnectBackoff.UpgradeRequired ? "Hay que actualizar el agente." : "Credenciales rechazadas o agente desactivado.")}");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException or ProtocolException)
        {
            ConsoleUi.Error($"No se pudo conectar con el relay: {ex.Message}");
        }

        return ExitError;
    }

    /// <summary>"run" (consola) y "service" (lo usa el Administrador de servicios).</summary>
    public static async Task<int> RunHostAsync(AgentPaths paths, bool insecureDev, bool asService)
    {
        AgentRuntimeSettings settings;
        try
        {
            ConfigStore store = new(paths, new DpapiSecretProtector());
            AgentConfig config = store.Load();
            settings = AgentRuntimeSettings.FromConfig(config, store.UnprotectSecret(config), insecureDev);
        }
        catch (Exception ex) when (ex is ConfigException or ArgumentException)
        {
            if (asService)
            {
                Directory.CreateDirectory(paths.LogDirectory);
                using Serilog.Core.Logger logger = AgentLogging.CreateLogger(paths.LogDirectory, console: false);
                logger.Error("No se puede iniciar el servicio: {Error}", ex.Message);
            }
            else
            {
                ConsoleUi.Error(ex.Message);
            }

            return ExitError;
        }

        if (!asService)
        {
            ConsoleUi.Info("Agente en ejecución en esta consola. Pulse Ctrl+C para detenerlo.");
        }

        using IHost host = AgentHost.Build(settings, paths, asService);
        await host.RunAsync();
        return Environment.ExitCode;
    }

    public static int Install(AgentPaths paths, bool insecureDev)
    {
        if (!File.Exists(paths.ConfigFile))
        {
            ConsoleUi.Error("No hay configuración. Ejecute primero el asistente: SageConnectedAgent.exe setup");
            return ExitError;
        }

        if (ServiceManager.IsInstalled)
        {
            ConsoleUi.Info("El servicio ya está instalado.");
            return ExitOk;
        }

        string executable = Environment.ProcessPath!;
        if (AgentInfo.IsSingleFile && !string.Equals(Path.GetFullPath(executable), Path.GetFullPath(paths.InstalledExecutable), StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(paths.InstallDirectory);
            File.Copy(executable, paths.InstalledExecutable, overwrite: true);
            executable = paths.InstalledExecutable;
            ConsoleUi.Success($"Programa copiado a {executable}.");
        }

        ServiceManager.Install(executable, insecureDev);
        FileSystemAcl.SecureDataDirectory(paths.DataDirectory);
        FileSystemAcl.SecureConfigFile(paths.ConfigFile);
        if (AgentInfo.IsSingleFile)
        {
            FileSystemAcl.SecureInstallDirectory(paths.InstallDirectory);
        }

        ConsoleUi.Success("Servicio instalado. Inícielo con: SageConnectedAgent.exe start");
        return ExitOk;
    }

    public static int Uninstall(AgentPaths paths, bool purge)
    {
        if (ServiceManager.IsInstalled)
        {
            ServiceManager.Uninstall();
            ConsoleUi.Success("Servicio detenido y eliminado.");
        }
        else
        {
            ConsoleUi.Info("El servicio no estaba instalado.");
        }

        if (purge)
        {
            foreach (string file in new[] { paths.ConfigFile, paths.StateFile })
            {
                File.Delete(file);
            }

            if (Directory.Exists(paths.UpdateDirectory))
            {
                Directory.Delete(paths.UpdateDirectory, recursive: true);
            }

            ConsoleUi.Success("Configuración eliminada. Los logs se conservan en " + paths.LogDirectory);
        }

        string current = Path.GetFullPath(Environment.ProcessPath!);
        if (Directory.Exists(paths.InstallDirectory))
        {
            if (current.StartsWith(Path.GetFullPath(paths.InstallDirectory), StringComparison.OrdinalIgnoreCase))
            {
                ConsoleUi.Info($"Puede borrar la carpeta {paths.InstallDirectory} cuando cierre esta ventana.");
            }
            else
            {
                Directory.Delete(paths.InstallDirectory, recursive: true);
                ConsoleUi.Success($"Carpeta {paths.InstallDirectory} eliminada.");
            }
        }

        return ExitOk;
    }

    public static int StartService()
    {
        if (!ServiceManager.IsInstalled)
        {
            ConsoleUi.Error("El servicio no está instalado. Ejecute el asistente: SageConnectedAgent.exe setup");
            return ExitError;
        }

        ServiceManager.Start();
        ConsoleUi.Success("Servicio iniciado.");
        return ExitOk;
    }

    public static int StopService()
    {
        if (!ServiceManager.IsInstalled)
        {
            ConsoleUi.Info("El servicio no está instalado.");
            return ExitOk;
        }

        ServiceManager.Stop();
        ConsoleUi.Success("Servicio detenido. SageConnected Online no podrá acceder a los datos hasta que lo inicie de nuevo.");
        return ExitOk;
    }

    private static bool TryLoad(AgentPaths paths, bool insecureDev, out AgentRuntimeSettings? settings)
    {
        settings = null;
        try
        {
            ConfigStore store = new(paths, new DpapiSecretProtector());
            AgentConfig config = store.Load();
            settings = AgentRuntimeSettings.FromConfig(config, store.UnprotectSecret(config), insecureDev);
            return true;
        }
        catch (Exception ex) when (ex is ConfigException or ArgumentException)
        {
            ConsoleUi.Error(ex.Message);
            return false;
        }
    }

    private static string Describe(SqlCheckResult? check) => check is null
        ? "sin datos"
        : $"{(check.Ok ? "correcta" : "FALLIDA")} — {check.Detail} ({check.CheckedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)})";
}
