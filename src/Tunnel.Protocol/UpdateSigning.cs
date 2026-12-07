using System.Text;

namespace Tunnel.Protocol;

/// <summary>
/// Formato del mensaje firmado de una actualización del agente. Lo comparten la herramienta de firma
/// (tools/ReleaseSigner) y el agente que la verifica: cualquier cambio rompe la compatibilidad.
/// </summary>
public static class UpdateSigning
{
    /// <summary>Prefijo de dominio: evita que una firma hecha para otra cosa valga como actualización.</summary>
    public const string Domain = "sageconnected-agent-update/v1";

    /// <summary>
    /// Bytes que se firman con Ed25519: <c>"sageconnected-agent-update/v1\n{versión}\n{sha256 en minúsculas}"</c> en UTF-8.
    /// </summary>
    public static byte[] SignedMessage(string version, string sha256Hex)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(sha256Hex);
        return Encoding.UTF8.GetBytes($"{Domain}\n{version}\n{sha256Hex.ToLowerInvariant()}");
    }
}
