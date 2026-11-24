using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Clipping.Tests;

[TestFixture]
[Category("Integration")]
public class ApiReliabilityTests
{
    private TestApplication application = null!;
    private HttpClient client = null!;
    private static readonly SelectionInput RestoreInput = new("safe", 3, 15, 40, 25, RestoreVideos: true);

    [SetUp]
    public void StartIsolatedApplication()
    {
        application = new TestApplication();
        client = application.CreateClient(new() { BaseAddress = new("http://localhost"), AllowAutoRedirect = false });
    }

    [TearDown]
    public void StopAndRemoveOnlyOwnedFixtures()
    {
        client?.Dispose();
        application?.Dispose();
        if (application is not null && Directory.Exists(application.Root)) Directory.Delete(application.Root, recursive: true);
    }

    [TestCase(CropStrategy.Center)]
    [TestCase(CropStrategy.Manual)]
    [TestCase(CropStrategy.Fit)]
    public async Task SavedRestorePreviewsAndZipPreserveBytesWithoutAiOrEncoding(CropStrategy strategy)
    {
        var fixture = await CreateSavedAsync(strategy);
        using var restore = await client.PostAsJsonAsync($"/api/saved-transcripts/{fixture.Id}/restore", RestoreInput);
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var snapshot = await restore.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(snapshot.GetProperty("progress").GetInt32(), Is.EqualTo(95));
        Assert.That(snapshot.GetProperty("status").GetString(), Is.EqualTo("ReadyForExport"));
        Assert.That(snapshot.GetProperty("renderSettings").GetProperty("strategy").GetString(), Is.EqualTo(strategy.ToString()));
        Assert.That(application.Runner.Calls.Select(c => c.Operation), Is.EqualTo(new[] { "Saved MP4 verification (ffprobe)" }));
        var url = $"/api/jobs/{fixture.Id}/clips/{fixture.ClipId}/download?generation={fixture.Generation}";
        using var preview = await client.GetAsync(url + "&preview=true");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(preview.Content.Headers.ContentType!.MediaType, Is.EqualTo("video/mp4"));
            Assert.That(preview.Content.Headers.ContentDisposition, Is.Null);
            Assert.That(await preview.Content.ReadAsByteArrayAsync(), Is.EqualTo(fixture.Bytes));
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new(0, 7);
        using var range = await client.SendAsync(request);
        Assert.That(range.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
        Assert.That(await range.Content.ReadAsByteArrayAsync(), Is.EqualTo(fixture.Bytes[..8]));
        using var download = await client.GetAsync($"/api/jobs/{fixture.Id}/download-all?generation={fixture.Generation}");
        Assert.That(download.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/zip"));
        Assert.That(download.Content.Headers.ContentDisposition!.DispositionType, Is.EqualTo("attachment"));
        using var zip = new ZipArchive(new MemoryStream(await download.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        Assert.That(zip.Entries, Has.Count.EqualTo(1));
        Assert.That(zip.Entries[0].FullName, Is.EqualTo($"short-01-{fixture.ClipId:N}.mp4"));
        await using var entry = zip.Entries[0].Open();
        using var contents = new MemoryStream();
        await entry.CopyToAsync(contents);
        Assert.That(contents.ToArray(), Is.EqualTo(fixture.Bytes));
        Assert.That(await File.ReadAllBytesAsync(fixture.VideoPath), Is.EqualTo(fixture.Bytes));
    }

    [Test]
    public async Task FitRenderRequestQueuesFramingWithoutDownloadingOrReanalyzing()
    {
        var fixture = await CreateSavedAsync();
        using var restore = await client.PostAsJsonAsync($"/api/saved-transcripts/{fixture.Id}/restore", RestoreInput);
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using var render = await client.PostAsJsonAsync($"/api/jobs/{fixture.Id}/render",
            new { strategy = "Fit", horizontalPosition = 0.5, verticalPosition = 0.5 });
        Assert.That(render.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using var job = await client.GetAsync($"/api/jobs/{fixture.Id}");
        var snapshot = await job.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(snapshot.GetProperty("status").GetString(), Is.EqualTo("QueuedForRendering"));
        Assert.That(snapshot.GetProperty("renderSettings").GetProperty("strategy").GetString(), Is.EqualTo("Fit"));
        Assert.That(application.Runner.Calls.Select(c => c.Operation), Is.EqualTo(new[] { "Saved MP4 verification (ffprobe)" }));
        Assert.That(await File.ReadAllBytesAsync(fixture.VideoPath), Is.EqualTo(fixture.Bytes));
    }

    [Test]
    public async Task ChangedMp4FailsIndividualAndZipDownloadsConsistently()
    {
        var fixture = await CreateSavedAsync();
        using var restored = await client.PostAsJsonAsync($"/api/saved-transcripts/{fixture.Id}/restore", RestoreInput);
        Assert.That(restored.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        await File.WriteAllBytesAsync(fixture.VideoPath, [1]);
        foreach (var url in new[]
        {
            $"/api/jobs/{fixture.Id}/clips/{fixture.ClipId}/download?generation={fixture.Generation}",
            $"/api/jobs/{fixture.Id}/download-all?generation={fixture.Generation}",
            $"/api/jobs/{fixture.Id}/download-all?generation={fixture.Generation}&validateOnly=true"
        })
        {
            using var response = await client.GetAsync(url);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Gone));
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain(application.Root));
        }
    }

    [Test]
    public async Task InvalidProbeResultNeverCreatesATrackedJob()
    {
        var fixture = await CreateSavedAsync();
        application.Runner.Metadata = "{}";
        using var response = await client.PostAsJsonAsync($"/api/saved-transcripts/{fixture.Id}/restore", RestoreInput);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var missing = await client.GetAsync($"/api/jobs/{fixture.Id}");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(File.Exists(fixture.VideoPath), Is.True);
    }

    [Test]
    public async Task DiscardedAndObsoleteResultsCannotBeDownloaded()
    {
        var fixture = await CreateSavedAsync();
        using var restored = await client.PostAsJsonAsync($"/api/saved-transcripts/{fixture.Id}/restore", RestoreInput);
        Assert.That(restored.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using var stale = await client.GetAsync($"/api/jobs/{fixture.Id}/download-all?generation={Guid.NewGuid()}");
        Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var cancelled = await client.PostAsync($"/api/jobs/{fixture.Id}/cancel", null);
        Assert.That(cancelled.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var unavailable = await client.GetAsync($"/api/jobs/{fixture.Id}/download-all?generation={fixture.Generation}");
        Assert.That(unavailable.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await File.ReadAllBytesAsync(fixture.VideoPath), Is.EqualTo(fixture.Bytes));
    }

    [Test]
    public async Task ConcurrentRestoresAreBoundedAndRequestCancellationReleasesCapacity()
    {
        var first = await CreateSavedAsync();
        var second = await CreateSavedAsync();
        application.Runner.Block = true;
        using var cancellation = new CancellationTokenSource();
        var one = client.PostAsJsonAsync($"/api/saved-transcripts/{first.Id}/restore", RestoreInput, cancellation.Token);
        var two = client.PostAsJsonAsync($"/api/saved-transcripts/{second.Id}/restore", RestoreInput, cancellation.Token);
        await application.Runner.TwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var overflow = await client.PostAsJsonAsync($"/api/saved-transcripts/{Guid.NewGuid()}/restore", RestoreInput);
        Assert.That(overflow.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(await overflow.Content.ReadAsStringAsync(), Does.Contain("Retry shortly"));
        cancellation.Cancel();
        foreach (var task in new[] { one, two }) Assert.That(async () => { using var response = await task; }, Throws.InstanceOf<OperationCanceledException>());
        await application.Runner.TwoCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        application.Runner.Block = false;
        using var retry = await client.PostAsJsonAsync($"/api/saved-transcripts/{first.Id}/restore", RestoreInput);
        Assert.That(retry.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
    }

    [Test]
    public async Task CrossOriginAndRemoteHostRequestsRemainRejected()
    {
        using var origin = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        origin.Headers.Add("Origin", "http://remote.example");
        using var originResponse = await client.SendAsync(origin);
        Assert.That(originResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        using var remote = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        remote.Headers.Host = "remote.example";
        using var remoteResponse = await client.SendAsync(remote);
        Assert.That(remoteResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task ManualUploadQueuesWithoutModelsAndAiJobCannotUseManualEndpoint()
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("true"), "authorized");
        form.Add(new StringContent("not-configured"), "whisperModel");
        form.Add(new StringContent("not-configured"), "ollamaModel");
        form.Add(new ByteArrayContent([0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0]), "video", "test.mp4");
        using var response = await client.PostAsync("/api/manual-jobs", form);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var snapshot = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(snapshot.GetProperty("isManual").GetBoolean(), Is.True);
        Assert.That(snapshot.GetProperty("whisperModel").GetString(), Is.Empty);
        Assert.That(snapshot.GetProperty("ollamaModel").GetString(), Is.Empty);
        Assert.That(application.Runner.Calls, Is.Empty);
        var id = snapshot.GetProperty("id").GetGuid();
        Assert.That(File.Exists(Path.Combine(application.Root, id.ToString("N"), "source.mp4")), Is.True);
        using var missingTranscript = await client.GetAsync($"/api/jobs/{id}/transcript");
        Assert.That(missingTranscript.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        var ai = await CreateSavedAsync();
        using var wrongMode = await client.PostAsJsonAsync($"/api/manual-jobs/{ai.Id}/render", new ManualRenderInput([new("0", "10")], new()));
        Assert.That(wrongMode.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ManualYouTubeInputUsesExistingAuthorizationAndUrlValidation(bool authorized)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(authorized ? "true" : "false"), "authorized");
        form.Add(new StringContent("https://youtu.be/ZrtuF9Gx9Bk"), "youtubeUrl");
        using var response = await client.PostAsync("/api/manual-jobs", form);
        Assert.That(response.StatusCode, Is.EqualTo(authorized ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest));
        if (authorized)
        {
            var snapshot = await response.Content.ReadFromJsonAsync<JsonElement>();
            var job = application.Services.GetRequiredService<JobStore>().Find(snapshot.GetProperty("id").GetGuid())!;
            Assert.That(job.YouTubeUrl, Is.EqualTo("https://www.youtube.com/watch?v=ZrtuF9Gx9Bk"));
            Assert.That(job.IsManual, Is.True);
        }
        Assert.That(application.Runner.Calls, Is.Empty);
    }

    [TestCase("20", "10")]
    [TestCase("0", "121")]
    [TestCase("1:60", "2:00")]
    public async Task InvalidManualRangesReturn400AndKeepPreparedSource(string start, string end)
    {
        var fixture = await CreateManualAsync();
        using var restored = await client.PostAsJsonAsync($"/api/saved-manual/{fixture.Id}/restore", new ManualRestoreInput());
        Assert.That(restored.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using var response = await client.PostAsJsonAsync($"/api/manual-jobs/{fixture.Id}/render", new ManualRenderInput([new(start, end)], new(CropStrategy.Fit)));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var job = application.Services.GetRequiredService<JobStore>().Find(fixture.Id)!;
        Assert.That(job.Snapshot().Status, Is.EqualTo(JobStatus.ReadyForVideoGeneration));
        Assert.That(job.GetManualPlan()!.Clips[0].StartSeconds, Is.EqualTo(45));
        Assert.That(application.Runner.Calls, Is.Empty);
    }

    [TestCase(CropStrategy.Center)]
    [TestCase(CropStrategy.Fit)]
    public async Task ManualSavedRestoreDownloadZipAndRerenderNeedNoTranscript(CropStrategy strategy)
    {
        var fixture = await CreateManualAsync(strategy);
        using var saved = await client.GetAsync("/api/saved-manual");
        Assert.That(await saved.Content.ReadAsStringAsync(), Does.Contain(fixture.Id.ToString()));
        using var restore = await client.PostAsJsonAsync($"/api/saved-manual/{fixture.Id}/restore", new ManualRestoreInput(true));
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var snapshot = await restore.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(snapshot.GetProperty("isManual").GetBoolean(), Is.True);
        Assert.That(snapshot.GetProperty("segmentCount").GetInt32(), Is.Zero);
        Assert.That(snapshot.GetProperty("renderSettings").GetProperty("strategy").GetString(), Is.EqualTo(strategy.ToString()));
        using var download = await client.GetAsync($"/api/jobs/{fixture.Id}/clips/{fixture.ClipId}/download?generation={fixture.Generation}");
        Assert.That(await download.Content.ReadAsByteArrayAsync(), Is.EqualTo(fixture.Bytes));
        using var zipResponse = await client.GetAsync($"/api/jobs/{fixture.Id}/download-all?generation={fixture.Generation}");
        using var zip = new ZipArchive(new MemoryStream(await zipResponse.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        Assert.That(zip.Entries, Has.Count.EqualTo(1));
        using var entry = zip.Entries[0].Open(); using var bytes = new MemoryStream(); await entry.CopyToAsync(bytes);
        Assert.That(bytes.ToArray(), Is.EqualTo(fixture.Bytes));
        using var render = await client.PostAsJsonAsync($"/api/manual-jobs/{fixture.Id}/render",
            new ManualRenderInput([new("0:45", "1:25"), new("1:30", "1:50")], new(strategy)));
        Assert.That(render.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        var job = application.Services.GetRequiredService<JobStore>().Find(fixture.Id)!;
        Assert.That(job.GetManualPlan()!.Clips.Select(c => c.DurationSeconds), Is.EqualTo(new[] { 40, 20 }));
        Assert.That(job.GetRender(), Is.Null);
        Assert.That(application.Runner.Calls.Select(c => c.Operation), Is.EqualTo(new[] { "Saved MP4 verification (ffprobe)" }));
        Assert.That(File.Exists(Path.Combine(application.Root, fixture.Id.ToString("N"), "transcript.json")), Is.False);
    }

    [Test]
    public async Task ManualCaptionsAndMissingSavedMp4FailExplicitly()
    {
        var fixture = await CreateManualAsync();
        await File.WriteAllBytesAsync(fixture.VideoPath, [1]);
        using var invalidRestore = await client.PostAsJsonAsync($"/api/saved-manual/{fixture.Id}/restore", new ManualRestoreInput(true));
        Assert.That(invalidRestore.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(application.Services.GetRequiredService<JobStore>().Find(fixture.Id), Is.Null);
        using var source = await client.PostAsJsonAsync($"/api/saved-manual/{fixture.Id}/restore", new ManualRestoreInput());
        Assert.That(source.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using var captions = await client.PostAsJsonAsync($"/api/manual-jobs/{fixture.Id}/render",
            new ManualRenderInput([new("0", "10")], new(Captions: new(true))));
        Assert.That(captions.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    private async Task<SavedFixture> CreateManualAsync(CropStrategy strategy = CropStrategy.Fit)
    {
        var id = Guid.NewGuid(); var generation = Guid.NewGuid();
        var plan = ManualClipPlan.Create(120, [new("0:45", "1:25")], 14400);
        var clip = plan.Clips[0];
        var storage = application.Services.GetRequiredService<JobStorage>();
        var directory = storage.DirectoryFor(id);
        await File.WriteAllBytesAsync(Path.Combine(directory, "source.mkv"), [0x1a, 0x45, 0xdf, 0xa3]);
        await storage.SaveJsonAsync(id, "manual.json", plan, CancellationToken.None);
        var batch = Path.Combine(directory, "renders", generation.ToString("N")); Directory.CreateDirectory(batch);
        var video = Path.Combine(batch, clip.Id.ToString("N") + ".mp4");
        byte[] bytes = [1, 2, 3, 4]; await File.WriteAllBytesAsync(video, bytes);
        await storage.SaveJsonAsync(id, "renders.json", new VideoRenderResult(generation, new(strategy),
            [new(clip.Id, "Manual clip 1", 45, 85, 40, 0, bytes.Length)]), CancellationToken.None);
        application.Runner.Metadata = TestData.OutputMetadata(40);
        return new(id, generation, clip.Id, video, bytes);
    }

    private async Task<SavedFixture> CreateSavedAsync(CropStrategy strategy = CropStrategy.Center)
    {
        var id = Guid.NewGuid();
        var selection = TestData.Selection;
        var clip = selection.Candidates.Single();
        var generation = Guid.NewGuid();
        var storage = application.Services.GetRequiredService<JobStorage>();
        var directory = storage.DirectoryFor(id);
        await File.WriteAllBytesAsync(Path.Combine(directory, "source.mkv"), [0x1a, 0x45, 0xdf, 0xa3]);
        await File.WriteAllTextAsync(Path.Combine(directory, "transcript.json"), JsonSerializer.Serialize(TestData.Transcript, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await storage.SaveJsonAsync(id, "candidates.json", selection, CancellationToken.None);
        var batch = Path.Combine(directory, "renders", generation.ToString("N"));
        Directory.CreateDirectory(batch);
        var video = Path.Combine(batch, clip.Id.ToString("N") + ".mp4");
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        await File.WriteAllBytesAsync(video, bytes);
        await storage.SaveJsonAsync(id, "renders.json", new VideoRenderResult(generation, new(strategy, Captions: new(true)),
            [new(clip.Id, clip.Title, clip.StartSeconds, clip.EndSeconds, clip.DurationSeconds, clip.EngagementScore, bytes.Length)]), CancellationToken.None);
        return new(id, generation, clip.Id, video, bytes);
    }

    private sealed record SavedFixture(Guid Id, Guid Generation, Guid ClipId, string VideoPath, byte[] Bytes);
    private sealed class TestApplication : WebApplicationFactory<Program>
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "local-shorts-tests-" + Guid.NewGuid().ToString("N"));
        internal ProbeRunner Runner { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..", "Clipping")));
            builder.ConfigureTestServices(services =>
            {
                var worker = services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(FoundationWorker));
                services.Remove(worker);
                services.Configure<LocalOptions>(options => options.StorageDirectory = Root);
                services.RemoveAll<IProcessRunner>();
                services.AddSingleton<IProcessRunner>(Runner);
                services.AddTransient<IStartupFilter, LoopbackFilter>();
            });
        }
    }
    private sealed class LoopbackFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) => { context.Connection.RemoteIpAddress = IPAddress.Loopback; return continuation(context); });
            next(app);
        };
    }
    private sealed class ProbeRunner : IProcessRunner
    {
        internal ConcurrentQueue<(string Operation, string[] Arguments)> Calls { get; } = new();
        internal string Metadata { get; set; } = TestData.OutputMetadata();
        internal bool Block { get; set; }
        internal TaskCompletionSource TwoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource TwoCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int started;
        private int cancelled;
        public async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation, int timeoutSeconds,
            CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576)
        {
            Calls.Enqueue((operation, arguments.ToArray()));
            if (Block)
            {
                if (Interlocked.Increment(ref started) == 2) TwoStarted.SetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException)
                {
                    if (Interlocked.Increment(ref cancelled) == 2) TwoCancelled.SetResult();
                    throw;
                }
            }
            token.ThrowIfCancellationRequested();
            return Metadata;
        }
    }
}