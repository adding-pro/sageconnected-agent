using Microsoft.Extensions.Hosting;

namespace SageConnected.Agent.Tunnel;

/// <summary>Servicio en segundo plano que ejecuta el túnel mientras el host esté en marcha.</summary>
public sealed class TunnelWorker : BackgroundService
{
    private readonly AgentTunnel _tunnel;

    public TunnelWorker(AgentTunnel tunnel)
    {
        _tunnel = tunnel;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => _tunnel.RunAsync(stoppingToken);
}
