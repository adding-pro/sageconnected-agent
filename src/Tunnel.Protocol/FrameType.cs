namespace Tunnel.Protocol;

/// <summary>Tipos de trama del protocolo v1 (primer byte de cada mensaje WebSocket).</summary>
public enum FrameType : byte
{
    Hello = 0x01,
    HelloAck = 0x02,
    Open = 0x03,
    OpenOk = 0x04,
    OpenFail = 0x05,
    Data = 0x06,
    WindowUpdate = 0x07,
    Close = 0x08,
    Ping = 0x09,
    Pong = 0x0A,
    Error = 0x0B,
}

/// <summary>Tipo de cierre que transporta una trama CLOSE.</summary>
public enum CloseKind : byte
{
    /// <summary>Semicierre: el emisor no enviará más DATA en este stream (equivale a FIN de TCP).</summary>
    Fin = 0x00,

    /// <summary>Cierre abrupto: el stream se descarta en ambos sentidos (equivale a RST de TCP).</summary>
    Abort = 0x01,
}
