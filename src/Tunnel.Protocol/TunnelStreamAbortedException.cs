namespace Tunnel.Protocol;

/// <summary>El stream se cerró de forma abrupta (CLOSE/Abort, caída de la conexión o timeout).</summary>
public sealed class TunnelStreamAbortedException : IOException
{
    public TunnelStreamAbortedException(string reason)
        : base($"Stream cerrado de forma abrupta: {reason}")
    {
        Reason = reason;
    }

    public string Reason { get; }
}
