using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed class OllamaClient(IHttpClientFactory clients, IOptions<LocalOptions> options, ILogger<OllamaClient> logger)
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectCallback = async (context, token) =>
        {
            var host = context.DnsEndPoint.Host.Trim('[', ']');
            var address = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
                : IPAddress.TryParse(host, out var parsed) && IPAddress.IsLoopback(parsed) ? parsed
                : throw new HttpRequestException("Ollama must run on loopback.");
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };

    public async Task<JsonDocument> JsonAsync(string endpoint, object? body, int timeoutSeconds, CancellationToken token)
    {
        if (!InputValidation.IsLocalServer(options.Value.OllamaAddress))
            throw new ProcessingException("Ollama address must be a local loopback HTTP server.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var client = clients.CreateClient("ollama");
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
                options.Value.OllamaAddress.TrimEnd('/') + endpoint);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Local Ollama {Endpoint} returned HTTP {Status}", endpoint, (int)response.StatusCode);
                throw new ProcessingException($"Local Ollama returned HTTP {(int)response.StatusCode}. Check the installed model, Ollama version, and server log.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + read > 2 * 1024 * 1024)
                    throw new ProcessingException("Ollama returned an oversized response.");
                output.Write(buffer, 0, read);
            }
            return JsonDocument.Parse(output.ToArray());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ProcessingException("Local Ollama timed out. Try a smaller model or increase OllamaTimeoutSeconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            logger.LogWarning(ex, "Local Ollama request failed: {Endpoint}", endpoint);
            throw new ProcessingException("Local Ollama is unavailable or returned invalid JSON. Start Ollama and install the selected local model explicitly.", ex);
        }
    }

    public static bool IsRemote(JsonElement model) => new[] { "remote_model", "remote_host" }
        .Any(key => model.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
            && (value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(value.GetString())));

    public static string[] LocalModels(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new ProcessingException("Ollama returned an invalid model list.");
        if (models.EnumerateArray().Any(model => model.ValueKind != JsonValueKind.Object
            || !model.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String))
            throw new ProcessingException("Ollama returned invalid model metadata.");
        return models.EnumerateArray().Where(m => !IsRemote(m))
            .Select(m => m.GetProperty("name").GetString()).OfType<string>()
            .Where(InputValidation.IsModelName).Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task EnsureLocalModelAsync(string model, CancellationToken token)
    {
        if (!InputValidation.IsModelName(model)) throw new ProcessingException("Choose a valid local model, not a cloud model.");
        using var tags = await JsonAsync("/api/tags", null, 10, token);
        var names = LocalModels(tags.RootElement);
        if (!names.Contains(model, StringComparer.Ordinal)
            && !names.Contains(model + ":latest", StringComparer.Ordinal))
            throw new ProcessingException("Selected Ollama model is not installed locally. Run ollama pull for a local model explicitly, then retry analysis.");
        using var show = await JsonAsync("/api/show", new { model }, 30, token);
        if (IsRemote(show.RootElement)) throw new ProcessingException("Cloud/remote Ollama models are not allowed.");
    }
}