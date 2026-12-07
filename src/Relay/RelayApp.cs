using System.Threading.RateLimiting;
using SageConnected.Relay.Agents;
using SageConnected.Relay.Data;
using SageConnected.Relay.Endpoints;
using SageConnected.Relay.Tunnels;
using SageConnected.Relay.Updates;
using Serilog;
using Serilog.Formatting.Compact;

namespace SageConnected.Relay;

/// <summary>Construcción de la aplicación del relay (la usan Program.cs y las pruebas).</summary>
public static class RelayApp
{
    public static WebApplication Create(
        string[] args,
        Action<RelayOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        var options = new RelayOptions();
        builder.Configuration.GetSection(RelayOptions.SectionName).Bind(options);
        configure?.Invoke(options);
        options.Validate();

        // Logs estructurados (JSON compacto) a la salida estándar.
        builder.Services.AddSerilog((services, logger) => logger
            .ReadFrom.Configuration(builder.Configuration)
            .Enrich.FromLogContext()
            .WriteTo.Console(new RenderedCompactJsonFormatter()));

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Listen(options.PublicEndPoint);
            kestrel.Listen(options.AdminEndPoint);
            kestrel.Listen(options.StatusEndPoint);
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<RelayStore>();
        builder.Services.AddSingleton<AgentSessionRegistry>();
        builder.Services.AddSingleton<UpdateManifestProvider>();
        builder.Services.AddSingleton<TunnelPortManager>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<TunnelPortManager>());
        builder.Services.AddSingleton<AgentAdminService>();
        builder.Services.AddSingleton<AgentConnectionHandler>();

        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(RelayEndpoints.EnrollRateLimitPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ClientAddress.Get(context, options),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
        });

        configureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseRelayZones(options);
        app.UseRateLimiter();
        app.UseWebSockets();
        RelayEndpoints.Map(app, options);

        if (!options.AdminEndPoint.Address.Equals(System.Net.IPAddress.Loopback) &&
            !options.AdminEndPoint.Address.Equals(System.Net.IPAddress.IPv6Loopback))
        {
            app.Logger.LogWarning(
                "La API de administración escucha en {AdminListen}: asegúrese de publicar ese puerto solo en 127.0.0.1. " +
                "Además del token, solo se aceptan peticiones desde {Sources}.",
                options.AdminEndPoint, string.Join(", ", options.AdminSources.Entries));
        }

        return app;
    }
}
