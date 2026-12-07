using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SageConnected.Agent.Config;

/// <summary>
/// Permisos NTFS del agente. La configuración (con el secreto cifrado) solo la leen SYSTEM,
/// Administradores y la cuenta virtual del servicio. Los logs y el estado los pueden leer los
/// usuarios del equipo, por transparencia; no contienen secretos.
/// </summary>
[SupportedOSPlatform("windows")]
public static class FileSystemAcl
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>%ProgramData%\SageConnectedAgent: el servicio escribe (logs, estado); los usuarios leen.</summary>
    public static void SecureDataDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (TryGetServiceSid() is { } service)
        {
            security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    /// <summary>config.json: sin herencia; solo SYSTEM, Administradores y lectura para el servicio.</summary>
    public static void SecureConfigFile(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        if (TryGetServiceSid() is { } service)
        {
            security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Read, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    /// <summary>
    /// Carpeta del ejecutable: el servicio necesita modificarla para aplicar actualizaciones firmadas;
    /// los usuarios solo pueden leer y ejecutar.
    /// </summary>
    public static void SecureInstallDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (TryGetServiceSid() is { } service)
        {
            security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    /// <summary>SID de NT SERVICE\SageConnectedAgent, o <c>null</c> si el servicio aún no existe.</summary>
    private static SecurityIdentifier? TryGetServiceSid()
    {
        try
        {
            return (SecurityIdentifier)new NTAccount(AgentInfo.ServiceAccount).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
    }
}
