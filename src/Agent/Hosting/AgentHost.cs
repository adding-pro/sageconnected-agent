using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SageConnected.Agent.Config;
using SageConnected.Agent.Tunnel;
using SageConnected.Agent.Update;
using Serilog;

namespace SageConnected.Agent.Hosting;

/// <summary>Construye el host del agente, como servicio de Windows o en consola ("run").</summary>
public static class AgentHost
{
    public static IHost Build(AgentRuntimeSettings settings, AgentPaths paths, bool asService)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
        });

        if (asService)
        {
            builder.Services.AddWindowsService(options => options.ServiceName = AgentInfo.ServiceName);
        }

        Directory.CreateDirectory(paths.LogDirectory);
        builder.Services.AddSerilog(AgentLogging.CreateLogger(paths.LogDirectory, console: !asService), dispose: true);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));

        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(sp => new AgentStateTracker(paths.StateFile, TimeProvider.System, settings));
        builder.Services.AddSingleton<IAuditLog>(_ => new FileAuditLog(paths.LogDirectory));
        builder.Services.AddSingleton<AgentTunnel>();
        builder.Services.AddHostedService<TunnelWorker>();
        builder.Services.AddHttpClient(RelayHttp.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => RelayHttp.CreateHandler(settings.ProxyUrl, settings.InsecureDev));

        if (asService)
        {
            // Las actualizaciones solo se aplican como servicio (necesitan el reinicio del SCM).
            builder.Services.AddSingleton(sp => new UpdateInstaller(
                paths, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<UpdateInstaller>>(), TimeProvider.System));
            builder.Services.AddSingleton<ServiceRestarter>();
            builder.Services.AddHostedService<UpdateService>();
        }

        return builder.Build();
    }
}
