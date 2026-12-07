namespace SageConnected.Agent.Config;

/// <summary>Rutas del agente. Por defecto, %ProgramData%\SageConnectedAgent y %ProgramFiles%\SageConnected Agent.</summary>
public sealed class AgentPaths
{
    public AgentPaths(string dataDirectory, string installDirectory)
    {
        DataDirectory = dataDirectory;
        InstallDirectory = installDirectory;
    }

    public static AgentPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SageConnectedAgent"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SageConnected Agent"));

    /// <summary>Configuración, estado, logs y descargas de actualización.</summary>
    public string DataDirectory { get; }

    /// <summary>Carpeta donde el asistente instala el ejecutable.</summary>
    public string InstallDirectory { get; }

    public string ConfigFile => Path.Combine(DataDirectory, "config.json");

    public string StateFile => Path.Combine(DataDirectory, "state.json");

    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    public string UpdateDirectory => Path.Combine(DataDirectory, "updates");

    public string UpdateStateFile => Path.Combine(UpdateDirectory, "update-state.json");

    public string InstalledExecutable => Path.Combine(InstallDirectory, "SageConnectedAgent.exe");
}
