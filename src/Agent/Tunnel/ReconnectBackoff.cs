using System.Net;

namespace SageConnected.Agent.Tunnel;

/// <summary>
/// Espera entre reconexiones: exponencial con variación aleatoria (de 1 s hasta 60 s). Si el relay
/// rechaza las credenciales se esperan 5 minutos; si exige una versión más nueva, 1 hora.
/// </summary>
public sealed class ReconnectBackoff
{
    public static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Maximum = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AuthenticationFailure = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan UpgradeRequired = TimeSpan.FromHours(1);

    private readonly Random _random;
    private int _attempt;

    public ReconnectBackoff(Random? random = null)
    {
        _random = random ?? Random.Shared;
    }

    /// <summary>Siguiente espera: un valor aleatorio entre la mitad y el total del techo actual.</summary>
    public TimeSpan Next()
    {
        double ceiling = Math.Min(Maximum.TotalSeconds, Initial.TotalSeconds * Math.Pow(2, _attempt));
        _attempt = Math.Min(_attempt + 1, 16);
        double seconds = (ceiling / 2) + (_random.NextDouble() * ceiling / 2);
        return TimeSpan.FromSeconds(Math.Max(seconds, Initial.TotalSeconds / 2));
    }

    /// <summary>Vuelve a empezar tras una conexión correcta.</summary>
    public void Reset() => _attempt = 0;

    /// <summary>Espera especial para un rechazo HTTP del relay, o <c>null</c> si se usa la normal.</summary>
    public static TimeSpan? ForRejection(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AuthenticationFailure,
        HttpStatusCode.UpgradeRequired => UpgradeRequired,
        _ => null,
    };
}
