using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class OllamaContractTests
{
    [TestCase("[]")]
    [TestCase("null")]
    [TestCase("\"text\"")]
    [TestCase("{}")]
    [TestCase("{\"done\":false}")]
    [TestCase("{\"done\":true,\"done_reason\":\"length\",\"message\":{\"content\":\"{}\"}}")]
    [TestCase("{\"error\":\"failed\"}")]
    public void IncompleteOrWrongShapedEnvelopeIsAnExplicitValidationError(string json)
    {
        using var response = JsonDocument.Parse(json);
        Assert.That(() => OllamaClipSelectionService.ReadContent(response.RootElement), Throws.TypeOf<ClipResponseException>());
    }

    [TestCase("[]")]
    [TestCase("{}")]
    [TestCase("{\"models\":[null]}")]
    [TestCase("{\"models\":[{}]}")]
    [TestCase("{\"models\":[{\"name\":123}]}")]
    public void InvalidModelListMetadataIsAProcessingError(string json)
    {
        using var response = JsonDocument.Parse(json);
        Assert.That(() => OllamaClient.LocalModels(response.RootElement), Throws.TypeOf<ProcessingException>());
    }

    [Test]
    public void ModelListDoesNotOfferRemoteCloudOrDuplicateModels()
    {
        using var response = JsonDocument.Parse("""{"models":[{"name":"safe:latest"},{"name":"safe:latest"},{"name":"remote","remote_host":"https://remote.example"},{"name":"model-cloud"}]}""");
        Assert.That(OllamaClient.LocalModels(response.RootElement), Is.EqualTo(new[] { "safe:latest" }));
    }

    [TestCase(HttpStatusCode.InternalServerError, "{}")]
    [TestCase(HttpStatusCode.OK, "invalid json")]
    public void HttpAndJsonFailuresNeverReturnSuccess(HttpStatusCode status, string body)
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }));
        var client = Create(handler);
        Assert.That(async () => { using var result = await client.JsonAsync("/api/tags", null, 10, CancellationToken.None); }, Throws.TypeOf<ProcessingException>());
    }

    [Test]
    public async Task CallerCancellationInterruptsAnActiveRequest()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Unreachable");
        });
        using var cancellation = new CancellationTokenSource();
        var task = Create(handler).JsonAsync("/api/tags", null, 30, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Assert.That(async () => { using var result = await task; }, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public void RemoteAddressIsRejectedBeforeSendingAnyHttpRequest()
    {
        var calls = 0;
        using var handler = new Handler((_, _) => { calls++; throw new InvalidOperationException("Must not be contacted"); });
        var client = Create(handler, "http://remote.example:11434");
        Assert.That(async () => { using var result = await client.JsonAsync("/api/tags", null, 10, CancellationToken.None); }, Throws.TypeOf<ProcessingException>());
        Assert.That(calls, Is.Zero);
    }

    [Test]
    public async Task ActualSelectionRequestExcludesQuotesAndResultSuppliesValidatedSourceSpeech()
    {
        var proposal = TestData.Proposal;
        proposal.Remove("openingHook");
        proposal.Remove("sourceQuote");
        JsonElement chat = default;
        using var handler = new Handler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            string body;
            if (path == "/api/tags") body = """{"models":[{"name":"safe"}]}""";
            else if (path == "/api/show") body = "{}";
            else
            {
                chat = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                body = JsonSerializer.Serialize(new { done = true, done_reason = "stop", message = new { content = TestData.Response(proposal) } });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var service = new OllamaClipSelectionService(Create(handler), Options.Create(new LocalOptions()), NullLogger<OllamaClipSelectionService>.Instance);
        var result = await service.SelectAsync(new(TestData.Transcript, "safe", TestData.Settings, (_, _) => { }), CancellationToken.None);
        var properties = chat.GetProperty("format").GetProperty("properties").GetProperty("clips").GetProperty("items").GetProperty("properties");
        Assert.That(properties.TryGetProperty("openingHook", out _), Is.False);
        Assert.That(properties.TryGetProperty("sourceQuote", out _), Is.False);
        using var prompt = JsonDocument.Parse(chat.GetProperty("messages")[1].GetProperty("content").GetString()!);
        var offered = prompt.RootElement.GetProperty("eligibleRanges")[0];
        Assert.That(offered.TryGetProperty("openingSpeech", out _), Is.False);
        Assert.That(offered.TryGetProperty("startSegment", out _), Is.True);
        Assert.That(offered.TryGetProperty("endSegment", out _), Is.True);
        Assert.That(prompt.RootElement.GetProperty("segments").GetArrayLength(), Is.EqualTo(TestData.Transcript.Segments.Count));
        Assert.That(result.Candidates.Single().OpeningHook, Is.EqualTo("This is sentence 0."));
        Assert.That(() => ClipCandidateParser.ValidateSaved(result, TestData.Transcript), Throws.Nothing);
    }

    private static OllamaClient Create(HttpMessageHandler handler, string address = "http://127.0.0.1:11434") =>
        new(new Factory(handler), Options.Create(new LocalOptions { OllamaAddress = address }), NullLogger<OllamaClient>.Instance);
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}