using SageConnected.Relay;

// Modo "healthcheck" para Docker: la imagen base no incluye curl.
if (args is ["healthcheck", ..])
{
    string url = args.Length > 1 ? args[1] : "http://127.0.0.1:8080/healthz";
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try
    {
        using HttpResponseMessage response = await http.GetAsync(new Uri(url));
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
    catch (TaskCanceledException)
    {
        return 1;
    }
}

try
{
    WebApplication app = RelayApp.Create(args);
    await app.RunAsync();
    return 0;
}
catch (InvalidOperationException ex) when (ex.Message.StartsWith("Configuración del relay no válida", StringComparison.Ordinal))
{
    // El relay se niega a arrancar con una configuración insegura.
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}
