using System.Text.Json;

namespace SageConnected.Agent.Config;

/// <summary>Lectura y escritura de config.json con permisos restringidos.</summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly AgentPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly bool _securePermissions;

    /// <param name="securePermissions">Aplicar permisos NTFS al guardar (desactivado solo en pruebas).</param>
    public ConfigStore(AgentPaths paths, ISecretProtector protector, bool securePermissions = true)
    {
        _paths = paths;
        _protector = protector;
        _securePermissions = securePermissions;
    }

    public bool Exists => File.Exists(_paths.ConfigFile);

    public AgentConfig Load()
    {
        if (!Exists)
        {
            throw new ConfigException($"No hay configuración en {_paths.ConfigFile}. Ejecute el asistente: SageConnectedAgent.exe setup");
        }

        try
        {
            AgentConfig config = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(_paths.ConfigFile), JsonOptions)
                ?? throw new ConfigException("config.json está vacío.");
            config.Validate();
            return config;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ConfigException("No tiene permisos para leer la configuración: ejecute el comando como administrador.", ex);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"config.json no es válido: {ex.Message}", ex);
        }
    }

    /// <summary>Guarda la configuración de forma atómica y aplica los permisos NTFS.</summary>
    public void Save(AgentConfig config)
    {
        config.Validate();
        Directory.CreateDirectory(_paths.DataDirectory);
        if (_securePermissions && OperatingSystem.IsWindows())
        {
            FileSystemAcl.SecureDataDirectory(_paths.DataDirectory);
        }

        string temp = _paths.ConfigFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, JsonOptions));
        File.Move(temp, _paths.ConfigFile, overwrite: true);
        if (_securePermissions && OperatingSystem.IsWindows())
        {
            FileSystemAcl.SecureConfigFile(_paths.ConfigFile);
        }
    }

    public string ProtectSecret(string secret) => _protector.Protect(secret);

    public string UnprotectSecret(AgentConfig config) => _protector.Unprotect(config.ProtectedSecret);
}
