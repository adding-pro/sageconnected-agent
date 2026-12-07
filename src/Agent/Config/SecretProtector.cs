using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SageConnected.Agent.Config;

/// <summary>Cifra el secreto del agente antes de guardarlo en disco.</summary>
public interface ISecretProtector
{
    string Protect(string secret);

    string Unprotect(string protectedSecret);
}

/// <summary>
/// DPAPI con ámbito de máquina: el secreto solo se puede descifrar en este equipo. El acceso al
/// fichero se limita además con permisos NTFS (SYSTEM, Administradores y la cuenta del servicio).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Entropía adicional fija: evita que otro programa que use DPAPI de máquina descifre el valor por casualidad.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SageConnectedAgent/secret/v1");

    public string Protect(string secret)
    {
        byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(data);
    }

    public string Unprotect(string protectedSecret)
    {
        try
        {
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(protectedSecret), Entropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new ConfigException(
                "No se pudo descifrar el secreto del agente (¿se copió config.json desde otro equipo?). Ejecute de nuevo el asistente.", ex);
        }
    }
}
