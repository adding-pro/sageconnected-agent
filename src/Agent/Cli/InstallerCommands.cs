using System.Globalization;
using System.Runtime.Versioning;
using System.ServiceProcess;
using SageConnected.Agent.Config;
using SageConnected.Agent.Enrollment;
using SageConnected.Agent.Service;
using SageConnected.Agent.Sql;
using SageConnected.Agent.Tunnel;

namespace SageConnected.Agent.Cli;

/// <summary>
/// Comandos que usa el instalador de Windows (SageConnectedAgent-Setup.exe) para validar cada pantalla antes de
/// seguir. Muestran el resultado en la consola y, con --result FICHERO, lo escriben en un INI (ver
/// <see cref="InstallerResult"/>). No cambian nada salvo "install --start".
/// </summary>
[SupportedOSPlatform("windows")]
internal static class InstallerCommands
{
    private static readonly TimeSpan RelayCheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SqlProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(45);

    /// <summary>detect-sql: lista las instancias de SQL Server encontradas.</summary>
    public static async Task<int> DetectSqlAsync(CommandLine args, CancellationToken cancellationToken)
    {
        List<SqlInstanceInfo> instances = await SqlInstanceDiscovery.DetectAsync(cancellationToken);
        InstallerResult result = InstallerResult.Success().Set("count", instances.Count.ToString(CultureInfo.InvariantCulture));
        ConsoleUi.Info(instances.Count == 0 ? "No se han encontrado instancias de SQL Server." : "Instancias de SQL Server encontradas:");
        for (int i = 0; i < instances.Count; i++)
        {
            SqlInstanceInfo instance = instances[i];
            string section = "sql" + (i + 1).ToString(CultureInfo.InvariantCulture);
            string target = SqlTargetResolver.TargetText(instance);
            result.Set(section, "target", target)
                .Set(section, "display", instance.Display)
                .Set(section, "port", instance.TcpPort?.ToString(CultureInfo.InvariantCulture))
                .Set(section, "version", instance.Version)
                .Set(section, "source", instance.Source);
            ConsoleUi.Info($"  {target}  ({instance.Version ?? "versión desconocida"}; {instance.Source})");
        }

        result.WriteIfRequested(args);
        return ExitCodes.Ok;
    }

    /// <summary>
    /// check-code: comprueba el formato del código de alta y que este equipo llega al relay por HTTPS (con el
    /// proxy indicado o el del sistema). No usa el código: el alta se hace después, una sola vez.
    /// </summary>
    public static async Task<int> CheckCodeAsync(CommandLine args, bool insecureDev, CancellationToken cancellationToken)
    {
        if (!EnrollmentCode.TryParse(args.Get("--code"), out EnrollmentCode? code))
        {
            return Fail(args, "El código de alta no tiene el formato correcto. Ejemplo: SCON-7K2M-Q9XT-4HDP@relay.adding.pro");
        }

        if (!TryGetProxy(args, out Uri? explicitProxy, out string? proxyError))
        {
            return Fail(args, proxyError!);
        }

        string? host = code!.RelayHost ?? args.Get("--relay");
        if (string.IsNullOrWhiteSpace(host))
        {
            return Fail(args, "Al código le falta el servidor (la parte de después de la @). Cópielo completo, tal como se lo enviamos.");
        }

        Uri relay;
        try
        {
            relay = RelayHttp.NormalizeRelayUrl(host, insecureDev);
        }
        catch (ArgumentException ex)
        {
            return Fail(args, ex.Message);
        }

        Uri? proxy = explicitProxy ?? SetupWizard.DetectSystemProxy(relay);
        try
        {
            using var http = new HttpClient(RelayHttp.CreateHandler(proxy, insecureDev)) { Timeout = RelayCheckTimeout };
            using HttpResponseMessage response = await http.GetAsync(RelayHttp.EndpointUri(relay, "/healthz"), cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            string reason = RelayHttp.DescribeFailure(ex);
            string via = proxy is null ? string.Empty : $" a través del proxy {proxy.Authority}";
            return Fail(
                args,
                $"No se puede conectar con {relay.Authority}{via}: {reason}. Compruebe que este equipo tiene salida a Internet " +
                "por HTTPS (puerto 443) y, si su empresa usa un proxy, indíquelo.");
        }

        ConsoleUi.Success($"Código con formato correcto. El servidor {relay.Authority} responde.");
        InstallerResult.Success()
            .Set("relay", relay.Authority)
            .Set("proxy", proxy?.Authority)
            .WriteIfRequested(args);
        return ExitCodes.Ok;
    }

    /// <summary>check-sql: comprueba que el servidor SQL indicado responde (TCP + PRELOGIN, sin iniciar sesión).</summary>
    public static async Task<int> CheckSqlAsync(CommandLine args, CancellationToken cancellationToken)
    {
        SqlTargetResolution resolution = await SqlTargetResolver.ResolveAsync(args.Get("--target"), SqlTargetResolver.BrowserTimeout, cancellationToken);
        if (resolution.Target is not { } target)
        {
            return Fail(args, resolution.Error!);
        }

        SqlProbeResult probe = await SqlServerProbe.CheckAsync(target, SqlProbeTimeout, cancellationToken);
        if (!probe.Ok)
        {
            return Fail(args, $"{target}: {probe.Detail}");
        }

        ConsoleUi.Success($"{target}: {probe.Detail}");
        InstallerResult.Success()
            .Set("target", target.ToString())
            .Set("detail", probe.Detail)
            .WriteIfRequested(args);
        return ExitCodes.Ok;
    }

    /// <summary>
    /// install --start: registra el servicio si hace falta, lo inicia y espera a que conecte con el relay.
    /// Sirve tanto para una instalación nueva como para una actualización con el instalador.
    /// </summary>
    public static int InstallAndStart(CommandLine args, AgentPaths paths, bool insecureDev)
    {
        try
        {
            int installed = AgentCommands.Install(paths, insecureDev);
            if (installed != ExitCodes.Ok)
            {
                return Fail(args, "No hay configuración del agente: el alta no se completó.", installed);
            }

            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            if (ServiceManager.GetStatus() != ServiceControllerStatus.Running)
            {
                ServiceManager.Start();
            }

            ConsoleUi.Success("Servicio iniciado. Esperando a que conecte con SageConnected Online...");
            AgentRuntimeState? state = WaitForConnection(paths, startedAt);
            bool connected = state?.Connection == "conectado";
            if (connected)
            {
                ConsoleUi.Success($"Conectado como «{state!.DisplayName}».");
            }
            else
            {
                ConsoleUi.Warning("El servicio está en marcha pero aún no ha conectado. Revise 'SageConnectedAgent.exe status' y los logs.");
            }

            InstallerResult.Success()
                .Set("connected", connected ? "1" : "0")
                .Set("displayName", state?.DisplayName)
                .Set("connection", state?.Connection)
                .Set("lastError", state?.LastError)
                .WriteIfRequested(args);
            return ExitCodes.Ok;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                       or System.ServiceProcess.TimeoutException)
        {
            return Fail(args, ex.Message);
        }
    }

    /// <summary>Espera a que el servicio publique en state.json una conexión posterior a su arranque.</summary>
    private static AgentRuntimeState? WaitForConnection(AgentPaths paths, DateTimeOffset startedAt)
    {
        DateTime deadline = DateTime.UtcNow + ConnectionWait;
        AgentRuntimeState? state = null;
        while (DateTime.UtcNow < deadline)
        {
            state = AgentStateTracker.Read(paths.StateFile);
            if (state is { Connection: "conectado", ConnectedSince: { } since } && since >= startedAt.AddSeconds(-5))
            {
                return state;
            }

            if (state?.Connection is "credenciales rechazadas" or "actualización necesaria")
            {
                return state;
            }

            Thread.Sleep(1000);
        }

        return state;
    }

    private static bool TryGetProxy(CommandLine args, out Uri? proxy, out string? error)
    {
        proxy = null;
        error = null;
        if (args.Get("--proxy") is not { Length: > 0 } text)
        {
            return true;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out proxy) && proxy.Scheme is "http" or "https")
        {
            return true;
        }

        proxy = null;
        error = $"El proxy '{text}' no es válido. Ejemplo: http://proxy.empresa.local:8080";
        return false;
    }

    private static int Fail(CommandLine args, string error, int exitCode = ExitCodes.Error)
    {
        ConsoleUi.Error(error);
        InstallerResult.Failure(error).WriteIfRequested(args);
        return exitCode;
    }
}
