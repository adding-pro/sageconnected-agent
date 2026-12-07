namespace Tunnel.Protocol;

/// <summary>Nivel de los mensajes de diagnóstico que emite el multiplexor.</summary>
public enum TunnelLogLevel
{
    Debug,
    Information,
    Warning,
}

/// <summary>Límites y temporizadores de una conexión de túnel.</summary>
public sealed class TunnelOptions
{
    /// <summary>Máximo de streams simultáneos por conexión (por defecto 32).</summary>
    public int MaxStreams { get; init; } = 32;

    /// <summary>Intervalo entre PING (por defecto 20 s).</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>La conexión se da por muerta si no se recibe nada durante este tiempo (por defecto 60 s).</summary>
    public TimeSpan DeadTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Un stream sin tráfico durante este tiempo se cierra (por defecto 30 min).</summary>
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Tiempo máximo que el relay espera OPEN_OK u OPEN_FAIL (por defecto 15 s).</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Máximo de bytes recibidos y aún no leídos en toda la conexión. Si es 0 se usa
    /// <c>MaxStreams × ventana inicial</c>, que es lo máximo que un par correcto puede enviar.
    /// </summary>
    public long MaxBufferedBytes { get; init; }

    /// <summary>Fuente de tiempo (sustituible en pruebas).</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Destino opcional de los mensajes de diagnóstico.</summary>
    public Action<TunnelLogLevel, string>? Log { get; init; }

    internal long EffectiveMaxBufferedBytes =>
        MaxBufferedBytes > 0 ? MaxBufferedBytes : (long)MaxStreams * ProtocolConstants.InitialWindow;
}
