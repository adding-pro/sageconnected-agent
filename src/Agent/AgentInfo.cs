using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SageConnected.Agent;

/// <summary>Datos fijos del producto y de esta compilación.</summary>
public static class AgentInfo
{
    public const string ServiceName = "SageConnectedAgent";
    public const string ServiceDisplayName = "SageConnected Agent";
    public const string ServiceDescription =
        "Conecta SageConnected Online con el SQL Server configurado en este equipo mediante un túnel saliente cifrado. " +
        "No guarda datos ni credenciales SQL. Puede detenerse o desinstalarse en cualquier momento.";

    public const string ServiceAccount = @"NT SERVICE\" + ServiceName;

    /// <summary>
    /// Versión del agente (de &lt;Version&gt; en Directory.Build.props), siempre con tres componentes x.y.z:
    /// la del ensamblado tiene cuatro (1.2.0.0) y <see cref="System.Version"/> no la considera igual a 1.2.0.
    /// </summary>
    public static Version Version { get; } = Normalize(typeof(AgentInfo).Assembly.GetName().Version);

    /// <summary>Versión en formato x.y.z.</summary>
    public static string VersionText { get; } = Version.ToString(3);

    /// <summary>Clave pública Ed25519 (Base64) compilada para verificar actualizaciones; vacía si no se configuró.</summary>
    public static string UpdatePublicKey { get; } =
        typeof(AgentInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdatePublicKey")?.Value ?? string.Empty;

    /// <summary>Descripción del sistema operativo para el HELLO.</summary>
    public static string OsDescription => RuntimeInformation.OSDescription;

    /// <summary>
    /// Indica si el proceso es el ejecutable único publicado (y no una compilación de desarrollo con DLL sueltas).
    /// </summary>
    [UnconditionalSuppressMessage(
        "SingleFile",
        "IL3000",
        Justification = "Se usa precisamente que Location está vacío dentro de un ejecutable único para detectarlo.")]
    public static bool IsSingleFile => string.IsNullOrEmpty(typeof(AgentInfo).Assembly.Location);

    /// <summary>Reduce una versión a sus tres primeros componentes (x.y.z).</summary>
    public static Version Normalize(Version? version) =>
        version is null ? new Version(0, 0, 0) : new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
}
