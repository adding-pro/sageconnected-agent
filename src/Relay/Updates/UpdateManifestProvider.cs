using System.Text.Json;

namespace SageConnected.Relay.Updates;

/// <summary>
/// Manifiesto firmado de la última versión del agente. El relay solo lo publica: la firma
/// (Ed25519 sobre versión y SHA-256) la verifica el agente con su clave pública compilada.
/// </summary>
public sealed record UpdateManifest(string Version, string Url, string Sha256, string Signature);

/// <summary>Lee el manifiesto desde disco (se recarga si el fichero cambia).</summary>
public sealed class UpdateManifestProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _path;
    private readonly ILogger<UpdateManifestProvider> _logger;
    private readonly object _lock = new();
    private DateTime _loadedWriteTime;
    private UpdateManifest? _cached;

    public UpdateManifestProvider(RelayOptions options, ILogger<UpdateManifestProvider> logger)
    {
        _path = options.UpdateManifestPath;
        _logger = logger;
    }

    /// <summary>Manifiesto vigente, o <c>null</c> si no hay ninguno publicado o no es válido.</summary>
    public UpdateManifest? GetCurrent()
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
            {
                _cached = null;
                return null;
            }

            DateTime writeTime = File.GetLastWriteTimeUtc(_path);
            if (writeTime == _loadedWriteTime)
            {
                return _cached;
            }

            _loadedWriteTime = writeTime;
            try
            {
                UpdateManifest? manifest = JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(_path), JsonOptions);
                _cached = IsValid(manifest) ? manifest : null;
                if (_cached is null)
                {
                    _logger.LogError("El manifiesto de actualización {Path} está incompleto o no es válido.", _path);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _logger.LogError("No se pudo leer el manifiesto de actualización {Path}: {Error}", _path, ex.Message);
                _cached = null;
            }

            return _cached;
        }
    }

    private static bool IsValid(UpdateManifest? manifest) =>
        manifest is not null &&
        System.Version.TryParse(manifest.Version, out _) &&
        Uri.TryCreate(manifest.Url, UriKind.Absolute, out _) &&
        manifest.Sha256.Length == 64 &&
        !string.IsNullOrWhiteSpace(manifest.Signature);
}
