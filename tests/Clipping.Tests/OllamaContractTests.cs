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
        Assert.That(prompt.RootElement.GetProperty("rangeColumns").EnumerateArray().Select(c => c.GetString()),
            Is.EqualTo(new[] { "rangeId", "startSegment", "endSegment", "durationSeconds" }));
        var expected = ClipRanges.Create(TestData.Transcript, TestData.Settings, 0, TestData.Transcript.Segments.Count - 1)[0];
        Assert.That(offered.GetArrayLength(), Is.EqualTo(4));
        Assert.That(offered[0].GetInt32(), Is.EqualTo(expected.RangeId));
        Assert.That(offered[1].GetInt32(), Is.EqualTo(expected.StartSegment));
        Assert.That(offered[2].GetInt32(), Is.EqualTo(expected.EndSegment));
        Assert.That(offered[3].GetDouble(), Is.EqualTo(expected.DurationSeconds));
        Assert.That(prompt.RootElement.GetProperty("segments").GetArrayLength(), Is.EqualTo(TestData.Transcript.Segments.Count));
        Assert.That(prompt.RootElement.GetProperty("segmentColumns").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "index", "text" }));
        for (var index = 0; index < TestData.Transcript.Segments.Count; index++)
        {
            var row = prompt.RootElement.GetProperty("segments")[index];
            Assert.That(row.GetArrayLength(), Is.EqualTo(2));
            Assert.That(row[0].GetInt32(), Is.EqualTo(index));
            Assert.That(row[1].GetString(), Is.EqualTo(TestData.Transcript.Segments[index].Text));
        }
        Assert.That(result.Candidates.Single().OpeningHook, Is.EqualTo("This is sentence 0."));
        Assert.That(() => ClipCandidateParser.ValidateSaved(result, TestData.Transcript), Throws.Nothing);
    }

    [Test]
    public async Task LongTranscriptBudgetsFullChatPayloadAndCoversEverySegment()
    {
        var transcript = new Transcript(420.9, "en", "tiny", "word estimates",
            Enumerable.Range(0, 1403).Select(i => new TranscriptSegment(Math.Round(i * 0.3, 2), Math.Round((i + 1) * 0.3, 2),
                i % 5 == 4 ? "spoken." : "spoken")).ToArray(), []);
        var prompts = new List<JsonElement>();
        using var handler = new Handler(async (request, token) =>
        {
            string body;
            if (request.RequestUri!.AbsolutePath == "/api/tags") body = """{"models":[{"name":"safe"}]}""";
            else if (request.RequestUri.AbsolutePath == "/api/show") body = "{}";
            else
            {
                var chat = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                var text = chat.GetProperty("messages")[1].GetProperty("content").GetString()!;
                var prompt = JsonSerializer.Deserialize<JsonElement>(text);
                Assert.That(text.Length + chat.GetProperty("format").GetRawText().Length + 1000, Is.LessThanOrEqualTo(16000));
                prompts.Add(prompt);
                var range = prompt.GetProperty("eligibleRanges")[0];
                var proposal = new Dictionary<string, object?> { ["rangeId"] = range[0].GetInt32(), ["title"] = "Spoken explanation",
                    ["description"] = "Source speech", ["reason"] = "Complete statement", ["engagementScore"] = 8 };
                body = JsonSerializer.Serialize(new { done = true, done_reason = "stop", prompt_eval_count = 8000,
                    message = new { content = TestData.Response(proposal) } });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var service = new OllamaClipSelectionService(Create(handler), Options.Create(new LocalOptions()), NullLogger<OllamaClipSelectionService>.Instance);
        var result = await service.SelectAsync(new(transcript, "safe", TestData.Settings, (_, _) => { }), CancellationToken.None);
        Assert.That(prompts.Count, Is.GreaterThan(1));
        Assert.That(prompts.SelectMany(p => p.GetProperty("segments").EnumerateArray().Select(s => s[0].GetInt32())).Distinct().Order(),
            Is.EqualTo(Enumerable.Range(0, 1403)));
        foreach (var (previous, next) in prompts.Zip(prompts.Skip(1)))
        {
            var last = previous.GetProperty("segments").EnumerateArray().Last();
            var first = next.GetProperty("segments")[0];
            Assert.That(transcript.Segments[last[0].GetInt32()].EndSeconds - transcript.Segments[first[0].GetInt32()].StartSeconds,
                Is.GreaterThanOrEqualTo(44.7));
        }
        Assert.That(() => ClipCandidateParser.ValidateSaved(result, transcript), Throws.Nothing);
    }

    [Test]
    public async Task TwoMinuteTranscriptWith120SecondMaximumFitsOneCompleteBudgetedPrompt()
    {
        var transcript = new Transcript(121.38, "en", "tiny", "word estimates",
            Enumerable.Range(0, 476).Select(i => new TranscriptSegment(Math.Round(i * 0.255, 3), Math.Round((i + 1) * 0.255, 3),
                i % 10 == 9 || i == 475 ? "spoken." : "spoken")).ToArray(), []);
        var settings = new ClipSelectionSettings(1, 15, 120, 100);
        var requests = 0;
        using var handler = new Handler(async (request, token) =>
        {
            string body;
            if (request.RequestUri!.AbsolutePath == "/api/tags") body = """{"models":[{"name":"safe"}]}""";
            else if (request.RequestUri.AbsolutePath == "/api/show") body = "{}";
            else
            {
                requests++;
                var chat = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                var text = chat.GetProperty("messages")[1].GetProperty("content").GetString()!;
                using var prompt = JsonDocument.Parse(text);
                Assert.That(text.Length + chat.GetProperty("format").GetRawText().Length + 1000, Is.LessThanOrEqualTo(16000));
                var segments = prompt.RootElement.GetProperty("segments");
                Assert.That(segments.GetArrayLength(), Is.EqualTo(476));
                Assert.That(segments[0][0].GetInt32(), Is.Zero);
                Assert.That(segments[475][0].GetInt32(), Is.EqualTo(475));
                var proposal = new { rangeId = prompt.RootElement.GetProperty("eligibleRanges")[0][0].GetInt32(),
                    title = "Spoken explanation", description = "Source speech", reason = "Complete statement", engagementScore = 8 };
                body = JsonSerializer.Serialize(new { done = true, done_reason = "stop", prompt_eval_count = 6000,
                    message = new { content = JsonSerializer.Serialize(new { clips = new[] { proposal } }) } });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var service = new OllamaClipSelectionService(Create(handler), Options.Create(new LocalOptions()), NullLogger<OllamaClipSelectionService>.Instance);
        var result = await service.SelectAsync(new(transcript, "safe", settings, (_, _) => { }), CancellationToken.None);
        Assert.That(requests, Is.EqualTo(1));
        var clip = result.Candidates.Single();
        Assert.That(clip.StartSeconds, Is.EqualTo(transcript.Segments[clip.StartSegment].StartSeconds));
        Assert.That(clip.EndSeconds, Is.EqualTo(transcript.Segments[clip.EndSegment].EndSeconds));
        Assert.That(() => ClipCandidateParser.ValidateSaved(result, transcript), Throws.Nothing);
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