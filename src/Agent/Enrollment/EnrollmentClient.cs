using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using SageConnected.Agent.Tunnel;
using Tunnel.Protocol;

namespace SageConnected.Agent.Enrollment;

/// <summary>Respuesta del relay a un alta correcta.</summary>
public sealed record EnrollmentResponse(string AgentId, string AgentSecret, string RelayHost);

/// <summary>Código de alta tal como lo escribe el usuario: "SCON-XXXX-XXXX-XXXX" o "SCON-XXXX-XXXX-XXXX@servidor".</summary>
public sealed partial record EnrollmentCode(string Code, string? RelayHost)
{
    public static bool TryParse(string? input, out EnrollmentCode? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string[] parts = input.Trim().Split('@', 2);
        string compact = parts[0].ToUpperInvariant().Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);
        if (!CodePattern().IsMatch(compact))
        {
            return false;
        }

        string body = compact[4..];
        code = new EnrollmentCode(
            $"SCON-{body[..4]}-{body[4..8]}-{body[8..]}",
            parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : null);
        return true;
    }

    [GeneratedRegex("^SCON[0-9A-Z]{12}$")]
    private static partial Regex CodePattern();
}

/// <summary>Alta del agente contra el relay (POST /agent/v1/enroll, HTTPS).</summary>
public sealed class EnrollmentClient
{
    private readonly HttpClient _http;

    public EnrollmentClient(HttpClient http)
    {
        _http = http;
    }

    /// <summary>Crea un cliente HTTP con proxy y TLS configurados mediante IHttpClientFactory.</summary>
    public static EnrollmentClient Create(Uri? proxyUrl, bool insecureDev)
    {
        ServiceProvider provider = new ServiceCollection()
            .AddHttpClient(RelayHttp.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => RelayHttp.CreateHandler(proxyUrl, insecureDev))
            .Services.BuildServiceProvider();
        return new EnrollmentClient(provider.GetRequiredService<IHttpClientFactory>().CreateClient(RelayHttp.HttpClientName));
    }

    public async Task<EnrollmentResponse> EnrollAsync(Uri relayUrl, EnrollmentCode code, string machineName, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsJsonAsync(
                RelayHttp.EndpointUri(relayUrl, ProtocolConstants.EnrollPath),
                new { enrollmentCode = code.Code, machineName },
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new EnrollmentException(
                $"No se pudo contactar con {relayUrl}: {ex.Message}. Compruebe la conexión a Internet, el proxy y que el puerto 443 de salida está permitido.", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                throw new EnrollmentException("El código de alta no es válido, ha caducado o ya se usó. Pida un código nuevo a SageConnected.");
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new EnrollmentException("Demasiados intentos. Espere un minuto y vuelva a probar.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new EnrollmentException($"El relay respondió con un error (HTTP {(int)response.StatusCode}).");
            }

            EnrollmentResponse? result = await response.Content.ReadFromJsonAsync<EnrollmentResponse>(cancellationToken).ConfigureAwait(false);
            if (result is null || string.IsNullOrEmpty(result.AgentId) || string.IsNullOrEmpty(result.AgentSecret))
            {
                throw new EnrollmentException("La respuesta del relay al alta está incompleta.");
            }

            return result;
        }
    }
}

/// <summary>Error de alta con un mensaje pensado para el usuario.</summary>
public sealed class EnrollmentException : Exception
{
    public EnrollmentException(string message)
        : base(message)
    {
    }

    public EnrollmentException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
