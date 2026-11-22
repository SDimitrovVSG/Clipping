using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Integration")]
public class YouTubeRedirectTests
{
    private string root = null!;
    private static readonly Uri Initial = new("https://first.googlevideo.com/videoplayback?stream=original");
    private static readonly byte[] MediaBytes = [1, 2, 3, 4];

    [SetUp]
    public void CreateOwnedDirectory()
    {
        root = Path.Combine(Path.GetTempPath(), "local-shorts-redirect-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "work"));
    }

    [TearDown]
    public void RemoveOwnedDirectory()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [TestCase(301)]
    [TestCase(302)]
    [TestCase(303)]
    [TestCase(307)]
    [TestCase(308)]
    public async Task ApprovedRedirectDownloadsTheFinalStream(int status)
    {
        using var handler = new Handler(index => index == 1
            ? Redirect(status, "https://second.googlevideo.com/videoplayback?stream=final") : Success());
        var path = await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Requests, Is.EqualTo(new[] { Initial, new Uri("https://second.googlevideo.com/videoplayback?stream=final") }));
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(MediaBytes));
        }
    }

    [Test]
    public async Task RelativePlaybackRedirectRemainsOnTheApprovedHost()
    {
        using var handler = new Handler(index => index == 1 ? Redirect(302, "/videoplayback?stream=final") : Success());
        await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None);
        Assert.That(handler.Requests[1], Is.EqualTo(new Uri("https://first.googlevideo.com/videoplayback?stream=final")));
    }

    [TestCase("https://evil.example/videoplayback")]
    [TestCase("https://googlevideo.com.evil.example/videoplayback")]
    [TestCase("http://second.googlevideo.com/videoplayback")]
    [TestCase("https://second.googlevideo.com:444/videoplayback")]
    [TestCase("https://user:password@second.googlevideo.com/videoplayback")]
    [TestCase("https://second.googlevideo.com/login")]
    [TestCase("https://127.0.0.1/videoplayback")]
    public void UnsafeRedirectIsRejectedBeforeItsDestinationIsRequested(string location)
    {
        using var handler = new Handler(_ => Redirect(302, location));
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("unapproved"));
        Assert.That(handler.Requests, Is.EqualTo(new[] { Initial }));
        Assert.That(File.Exists(Path.Combine(root, "work", "video-stream")), Is.False);
    }

    [Test]
    public void MissingLocationDoesNotReturnAPartialSuccess()
    {
        using var handler = new Handler(_ => new(HttpStatusCode.Found));
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("missing"));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ExactlyThreeRedirectsAreAccepted()
    {
        using var handler = new Handler(index => index <= 3 ? Redirect(302, $"/videoplayback?hop={index}") : Success());
        await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(4));
    }

    [Test]
    public void FourthRedirectStopsWithoutRequestingAFifthUrl()
    {
        using var handler = new Handler(index => Redirect(302, $"/videoplayback?hop={index}"));
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("three-redirect"));
        Assert.That(handler.Requests, Has.Count.EqualTo(4));
    }

    [Test]
    public void ForbiddenResponseIsStillRejectedWithoutRetryOrBypass()
    {
        using var handler = new Handler(_ => new(HttpStatusCode.Forbidden));
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("access may be restricted"));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void RedirectDoesNotResetTheDownloadSizeBudget()
    {
        using var handler = new Handler(index => index == 1 ? Redirect(302, "/videoplayback?final=1") : Success());
        Assert.That(async () => await Create(handler, maxBytes: 3).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("size limit"));
    }

    [Test]
    public void AutomaticRedirectsRemainDisabled()
    {
        using var handler = YouTubeNetwork.MediaHandler();
        Assert.That(handler.AllowAutoRedirect, Is.False);
        Assert.That(handler.UseProxy, Is.False);
        Assert.That(handler.UseCookies, Is.False);
        Assert.That(handler.ConnectCallback, Is.Not.Null);
    }

    [Test]
    public async Task InterruptedReadRestartsWithoutAppendingPartialBytesOrDoubleCountingBudget()
    {
        using var handler = new Handler(index => index == 1
            ? new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream()) } : Success());
        await Create(handler, maxBytes: 4).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(root, "work", "video-stream")), Is.EqualTo(MediaBytes));
    }

    [Test]
    public void PersistentInterruptedReadsStopAfterThreeAttemptsAndDeletePartialFile()
    {
        using var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream()) });
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("three attempts"));
        Assert.That(handler.Requests, Has.Count.EqualTo(3));
        Assert.That(File.Exists(Path.Combine(root, "work", "video-stream")), Is.False);
        Assert.That(File.Exists(Path.Combine(root, "source.mkv")), Is.False);
    }

    [Test]
    public async Task TruncatedSuccessfulResponseIsRetriedRatherThanMerged()
    {
        using var handler = new Handler(index =>
        {
            var response = Success();
            if (index == 1) response.Content.Headers.ContentLength = 10;
            return response;
        });
        await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(root, "work", "video-stream")), Is.EqualTo(MediaBytes));
    }

    [Test]
    public void DiskFailureDoesNotTriggerNetworkRetries()
    {
        Directory.CreateDirectory(Path.Combine(root, "work", "video-stream"));
        using var handler = new Handler(_ => Success());
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), CancellationToken.None),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void CallerCancellationStopsRetriesAndDeletesPartialFile()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(cancellation)) });
        Assert.That(async () => await Create(handler).DownloadAsync("https://youtu.be/abcdefghijk", root, Path.Combine(root, "work"), cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(File.Exists(Path.Combine(root, "work", "video-stream")), Is.False);
    }

    private sealed class InterruptedStream(CancellationTokenSource? cancellation = null) : MemoryStream(MediaBytes)
    {
        private bool read;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (!read)
            {
                read = true;
                buffer.Span[0] = MediaBytes[0];
                return ValueTask.FromResult(1);
            }
            cancellation?.Cancel();
            token.ThrowIfCancellationRequested();
            throw new IOException("Simulated connection forcibly closed by remote host.");
        }
    }

    private YouTubeDownloader Create(HttpMessageHandler handler, long maxBytes = 100) => new(new Runner(),
        Options.Create(new LocalOptions { MaxUploadBytes = maxBytes }), new TestEnvironment(root), new Factory(handler), NullLogger<YouTubeDownloader>.Instance);

    private static HttpResponseMessage Success() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(MediaBytes) };
    private static HttpResponseMessage Redirect(int status, string location)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.Location = new(location, UriKind.RelativeOrAbsolute);
        return response;
    }
    private sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(Requests.Count));
        }
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class Runner : IProcessRunner
    {
        public async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation, int timeoutSeconds,
            CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576)
        {
            token.ThrowIfCancellationRequested();
            if (operation == "YouTube metadata retrieval (yt-dlp)")
                return JsonSerializer.Serialize(new { id = "abcdefghijk", extractor_key = "Youtube", availability = "public", duration = 30, url = Initial.AbsoluteUri });
            await File.WriteAllBytesAsync(arguments[^1], MediaBytes, token);
            return "";
        }
    }
}