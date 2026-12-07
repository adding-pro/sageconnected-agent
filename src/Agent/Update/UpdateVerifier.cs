using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Tunnel.Protocol;

namespace SageConnected.Agent.Update;

/// <summary>Manifiesto publicado por el relay en /agent/v1/update.</summary>
public sealed record UpdateManifest(string Version, string Url, string Sha256, string Signature);

/// <summary>
/// Verificación de actualizaciones: SHA-256 del ejecutable descargado y firma Ed25519 sobre
/// (versión + SHA-256) con la clave pública compilada en el agente. Si algo no cuadra, no se instala.
/// </summary>
public static class UpdateVerifier
{
    /// <summary>Mensaje exacto que se firma (ver docs/TUNNEL.md, "Actualizaciones automáticas").</summary>
    public static byte[] SignedMessage(string version, string sha256Hex) => UpdateSigning.SignedMessage(version, sha256Hex);

    /// <summary>Comprueba la firma Ed25519 del manifiesto.</summary>
    public static bool VerifySignature(UpdateManifest manifest, string publicKeyBase64)
    {
        try
        {
            byte[] publicKey = Convert.FromBase64String(publicKeyBase64);
            byte[] signature = Convert.FromBase64String(manifest.Signature);
            if (publicKey.Length != Ed25519PublicKeyParameters.KeySize || signature.Length != Ed25519.SignatureSize)
            {
                return false;
            }

            byte[] message = SignedMessage(manifest.Version, manifest.Sha256);
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>SHA-256 de un fichero en hexadecimal (minúsculas).</summary>
    public static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Compara dos hashes hexadecimales sin distinguir mayúsculas y en tiempo constante.</summary>
    public static bool HashesEqual(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a.ToLowerInvariant()), Encoding.ASCII.GetBytes(b.ToLowerInvariant()));
}

/// <summary>Constantes de Ed25519 que BouncyCastle no expone como públicas en todas las versiones.</summary>
internal static class Ed25519
{
    public const int SignatureSize = 64;
}
