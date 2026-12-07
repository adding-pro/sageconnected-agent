using System.Security.Cryptography;
using System.Text;

namespace SageConnected.Relay.Security;

/// <summary>
/// Secretos de agente, códigos de alta y comparación de tokens. Nunca se guardan en claro:
/// del secreto solo se guarda SHA-256(sal ‖ secreto) y del código de alta solo SHA-256(código).
/// </summary>
public static class Credentials
{
    // Alfabeto Crockford Base32: sin I, L, O ni U para evitar confusiones al dictar el código.
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const string CodePrefix = "SCON";
    private const int CodeGroups = 3;
    private const int CodeGroupLength = 4;

    /// <summary>Genera un secreto de agente de 256 bits (Base64 URL, 43 caracteres).</summary>
    public static string GenerateAgentSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Calcula el hash con sal de un secreto de agente.</summary>
    public static (byte[] Hash, byte[] Salt) HashSecret(string secret)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return (SaltedHash(salt, secret), salt);
    }

    /// <summary>Comprueba un secreto en tiempo constante.</summary>
    public static bool VerifySecret(string secret, byte[] hash, byte[] salt) =>
        CryptographicOperations.FixedTimeEquals(SaltedHash(salt, secret), hash);

    /// <summary>Genera un código de alta con el formato SCON-XXXX-XXXX-XXXX (60 bits aleatorios).</summary>
    public static string GenerateEnrollmentCode()
    {
        var builder = new StringBuilder(CodePrefix);
        for (int group = 0; group < CodeGroups; group++)
        {
            builder.Append('-');
            for (int i = 0; i < CodeGroupLength; i++)
            {
                builder.Append(CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Normaliza un código introducido por una persona: ignora mayúsculas, espacios, guiones y un
    /// posible sufijo "@servidor"; corrige O→0 e I/L→1. Devuelve <c>null</c> si el formato no es válido.
    /// </summary>
    public static string? NormalizeEnrollmentCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        string value = input.Split('@', 2)[0].ToUpperInvariant().Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        int bodyLength = CodeGroups * CodeGroupLength;
        if (value.Length != CodePrefix.Length + bodyLength || !value.StartsWith(CodePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        string body = new(value[CodePrefix.Length..].Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c }).ToArray());
        if (body.Any(c => !CodeAlphabet.Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }

        return $"{CodePrefix}-{body[..4]}-{body[4..8]}-{body[8..12]}";
    }

    /// <summary>Hash con el que se guarda y busca un código de alta ya normalizado.</summary>
    public static byte[] HashEnrollmentCode(string normalizedCode) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode));

    /// <summary>Compara dos tokens en tiempo constante (independiente de su longitud).</summary>
    public static bool TokensEqual(string? provided, string expected)
    {
        if (provided is null)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }

    /// <summary>Genera un identificador de agente legible: agt-xxxxxxxxxxxx.</summary>
    public static string GenerateAgentId()
    {
        var builder = new StringBuilder("agt-");
        for (int i = 0; i < 12; i++)
        {
            builder.Append(char.ToLowerInvariant(CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]));
        }

        return builder.ToString();
    }

    private static byte[] SaltedHash(byte[] salt, string secret)
    {
        byte[] secretBytes = Encoding.UTF8.GetBytes(secret);
        byte[] input = new byte[salt.Length + secretBytes.Length];
        salt.CopyTo(input, 0);
        secretBytes.CopyTo(input, salt.Length);
        return SHA256.HashData(input);
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
