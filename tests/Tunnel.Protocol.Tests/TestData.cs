using System.Security.Cryptography;

namespace Tunnel.Protocol.Tests;

/// <summary>Generación de datos pseudoaleatorios reproducibles y cálculo de SHA-256 en streaming.</summary>
internal static class TestData
{
    /// <summary>Escribe <paramref name="size"/> bytes aleatorios en trozos de tamaño variable y devuelve su SHA-256.</summary>
    public static async Task<byte[]> WriteRandomAsync(Stream stream, int seed, long size)
    {
        var random = new Random(seed);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[200_000];
        long remaining = size;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, random.Next(1, buffer.Length));
            random.NextBytes(buffer.AsSpan(0, chunk));
            hash.AppendData(buffer, 0, chunk);
            await stream.WriteAsync(buffer.AsMemory(0, chunk));
            remaining -= chunk;
        }

        return hash.GetHashAndReset();
    }

    /// <summary>Lee hasta el final del stream y devuelve el SHA-256 y el total de bytes.</summary>
    public static async Task<(byte[] Hash, long Bytes)> ReadToEndHashAsync(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[37_000];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            total += read;
        }

        return (hash.GetHashAndReset(), total);
    }
}
