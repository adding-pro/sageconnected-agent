// Firma de versiones del agente de SageConnected.
//
//   keygen                              Genera un par de claves Ed25519 (base64).
//   sign --key-env VAR | --key-file F   Firma un ejecutable y escribe el manifiesto de actualización.
//        --version X.Y.Z --file SageConnectedAgent.exe --url https://... [--out update-manifest.json]
//   verify --public-key BASE64 --manifest update-manifest.json [--file SageConnectedAgent.exe]
//
// La clave privada nunca se pasa como argumento (quedaría en el historial y en la lista de procesos):
// se lee de una variable de entorno o de un fichero.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Tunnel.Protocol;

Console.OutputEncoding = Encoding.UTF8;

// El manifiesto no se incrusta en HTML: se evita escapar "+" y "/" para que sea legible.
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

try
{
    return args.FirstOrDefault() switch
    {
        "keygen" => KeyGen(),
        "sign" => await SignAsync(Options.Parse(args.Skip(1))).ConfigureAwait(false),
        "verify" => await VerifyAsync(Options.Parse(args.Skip(1))).ConfigureAwait(false),
        _ => Usage(),
    };
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 2;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or JsonException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static int Usage()
{
    Console.WriteLine("""
        SageConnected Release Signer: firma de las actualizaciones del agente.

        Uso:
          SageConnectedReleaseSigner keygen
          SageConnectedReleaseSigner sign (--key-env VARIABLE | --key-file FICHERO) --version X.Y.Z
                                          --file SageConnectedAgent.exe --url URL [--out update-manifest.json]
          SageConnectedReleaseSigner verify --public-key BASE64 --manifest update-manifest.json [--file SageConnectedAgent.exe]

        keygen muestra la clave privada (guárdela como secreto UPDATE_SIGNING_KEY) y la pública
        (variable UPDATE_PUBLIC_KEY, que se compila en el agente con -p:UpdatePublicKey=...).
        """);
    return 2;
}

static int KeyGen()
{
    var privateKey = new Ed25519PrivateKeyParameters(new SecureRandom());
    Console.WriteLine("La clave privada es un secreto: guárdela en UPDATE_SIGNING_KEY y no la publique.");
    Console.WriteLine($"Clave privada: {Convert.ToBase64String(privateKey.GetEncoded())}");
    Console.WriteLine($"Clave pública: {Convert.ToBase64String(privateKey.GeneratePublicKey().GetEncoded())}");
    return 0;
}

async Task<int> SignAsync(Options options)
{
    string version = options.Required("version");
    if (!Version.TryParse(version, out Version? parsed) || parsed.Build < 0 || parsed.Revision >= 0)
    {
        throw new ArgumentException($"La versión '{version}' debe tener la forma X.Y.Z.");
    }

    string file = options.Required("file");
    string url = options.Required("url");
    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
    {
        throw new ArgumentException("--url debe ser una dirección https.");
    }

    Ed25519PrivateKeyParameters key = LoadPrivateKey(options);
    string sha256 = await Sha256Async(file).ConfigureAwait(false);
    byte[] message = UpdateSigning.SignedMessage(version, sha256);
    var signer = new Ed25519Signer();
    signer.Init(true, key);
    signer.BlockUpdate(message, 0, message.Length);
    string signature = Convert.ToBase64String(signer.GenerateSignature());

    var manifest = new Manifest(version, url, sha256, signature);
    string output = options.Get("out") ?? "update-manifest.json";
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(manifest, jsonOptions)).ConfigureAwait(false);
    Console.WriteLine($"Manifiesto escrito en {output}: versión {version}, SHA-256 {sha256}.");
    Console.WriteLine($"Clave pública correspondiente: {Convert.ToBase64String(key.GeneratePublicKey().GetEncoded())}");
    return 0;
}

async Task<int> VerifyAsync(Options options)
{
    byte[] publicKeyBytes = Convert.FromBase64String(options.Required("public-key"));
    if (publicKeyBytes.Length != Ed25519PublicKeyParameters.KeySize)
    {
        throw new ArgumentException("La clave pública no es una clave Ed25519 válida.");
    }

    Manifest manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(options.Required("manifest")).ConfigureAwait(false), jsonOptions)
        ?? throw new FormatException("Manifiesto vacío.");
    byte[] message = UpdateSigning.SignedMessage(manifest.Version, manifest.Sha256);
    var verifier = new Ed25519Signer();
    verifier.Init(false, new Ed25519PublicKeyParameters(publicKeyBytes, 0));
    verifier.BlockUpdate(message, 0, message.Length);
    if (!verifier.VerifySignature(Convert.FromBase64String(manifest.Signature)))
    {
        Console.Error.WriteLine("FIRMA NO VÁLIDA: el manifiesto no corresponde a esta clave pública.");
        return 1;
    }

    if (options.Get("file") is { } file)
    {
        string sha256 = await Sha256Async(file).ConfigureAwait(false);
        if (!string.Equals(sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"El SHA-256 del fichero ({sha256}) no coincide con el del manifiesto.");
            return 1;
        }
    }

    Console.WriteLine($"Firma correcta: versión {manifest.Version}.");
    return 0;
}

static Ed25519PrivateKeyParameters LoadPrivateKey(Options options)
{
    string? base64 = options.Get("key-env") is { } variable
        ? Environment.GetEnvironmentVariable(variable) ?? throw new ArgumentException($"La variable de entorno {variable} no está definida.")
        : options.Get("key-file") is { } path
            ? File.ReadAllText(path).Trim()
            : throw new ArgumentException("Indique --key-env VARIABLE o --key-file FICHERO.");
    byte[] bytes = Convert.FromBase64String(base64.Trim());
    if (bytes.Length != Ed25519PrivateKeyParameters.KeySize)
    {
        throw new ArgumentException("La clave privada no es una clave Ed25519 válida (32 bytes en base64).");
    }

    return new Ed25519PrivateKeyParameters(bytes, 0);
}

static async Task<string> Sha256Async(string path)
{
    await using FileStream stream = File.OpenRead(path);
    byte[] hash = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
    return Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
}

/// <summary>Manifiesto que sirve el relay en /agent/v1/update.</summary>
internal sealed record Manifest(string Version, string Url, string Sha256, string Signature);

/// <summary>Opciones "--nombre valor".</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public static Options Parse(IEnumerable<string> args)
    {
        var options = new Options();
        using IEnumerator<string> e = args.GetEnumerator();
        while (e.MoveNext())
        {
            string name = e.Current;
            if (!name.StartsWith("--", StringComparison.Ordinal) || !e.MoveNext())
            {
                throw new ArgumentException($"Argumento no válido: {name}");
            }

            options._values[name[2..]] = e.Current;
        }

        return options;
    }

    public string? Get(string name) => _values.GetValueOrDefault(name);

    public string Required(string name) => Get(name) ?? throw new ArgumentException($"Falta --{name}.");
}
