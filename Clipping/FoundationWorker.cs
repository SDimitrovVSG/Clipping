using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed class FoundationWorker(JobStore jobs, JobStorage storage, DependencyChecker dependencies,
    VideoService video, YouTubeDownloader downloader, ITranscriptionService transcription,
    IClipSelectionService clipSelection,
    IVideoGenerationService generation,
    IOptions<LocalOptions> options,
    ILogger<FoundationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await dependencies.CheckAsync(stoppingToken);
        await Task.WhenAll(ProcessAsync(stoppingToken), CleanupAsync(stoppingToken));
    }
    private async Task ProcessAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in jobs.Reader.ReadAllAsync(stoppingToken))
        {
            job.SetProcessing(true);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                if (job.Snapshot().Status == JobStatus.QueuedForRendering)
                {
                    await RenderAsync(job, linked.Token);
                    continue;
                }
                if (job.Snapshot().Status == JobStatus.QueuedForClipSelection)
                {
                    await SelectAsync(job, linked.Token);
                    continue;
                }
                if (!job.Transition(JobStatus.Preparing, 10, "Checking stored input")) continue;
                var directory = storage.DirectoryFor(job.Id);
                var work = Path.Combine(directory, "work");
                Directory.CreateDirectory(work);
                if (job.YouTubeUrl is not null)
                {
                    if (!job.Transition(JobStatus.Downloading, 12, "Downloading authorized public YouTube video")) continue;
                    job.SourcePath = await downloader.DownloadAsync(job.YouTubeUrl, directory, work, linked.Token);
                }
                if (job.YouTubeUrl is null && (job.SourcePath is null || !File.Exists(job.SourcePath)))
                    throw new IOException("Stored input is missing.");
                linked.Token.ThrowIfCancellationRequested();
                if (job.SourcePath is null) throw new ProcessingException("The source video is missing.");
                if (job.IsManual)
                {
                    var manualDuration = await video.ProbeAsync(job.SourcePath, linked.Token);
                    var plan = new ManualClipPlan(manualDuration, []);
                    await storage.SaveJsonAsync(job.Id, "manual.json", plan, linked.Token);
                    linked.Token.ThrowIfCancellationRequested();
                    job.CompleteManual(plan);
                    continue;
                }
                if (!job.Transition(JobStatus.ExtractingAudio, 20, "Inspecting video and extracting 16 kHz mono audio")) continue;
                var duration = await video.ProbeAsync(job.SourcePath, linked.Token);
                var audio = await video.ExtractAudioAsync(job.SourcePath, work, duration, linked.Token);
                if (!job.Transition(JobStatus.Transcribing, 25, "Starting local speech transcription")) continue;
                var result = await transcription.TranscribeAsync(new(audio, work, job.Snapshot().WhisperModel,
                    duration, job.ReportTranscription), linked.Token);
                var temporary = Path.Combine(directory, "transcript.json.tmp");
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                    await JsonSerializer.SerializeAsync(output, result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                File.Move(temporary, Path.Combine(directory, "transcript.json"));
                if (!job.Complete(result)) continue;
                logger.LogInformation("Job {JobId} transcribed: {Count} segments", job.Id, result.Segments.Count);
                storage.DeleteWork(job.Id);
                await SelectAsync(job, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                job.Cancel();
                logger.LogInformation("Job {JobId} cancelled", job.Id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Video processing failed for job {JobId}", job.Id);
                if (job.Snapshot().Status == JobStatus.RenderingVideos)
                {
                    job.RenderFailed(ex is ProcessingException ? ex.Message : "Video rendering failed. Suggestions are retained. Check disk space and the application log.");
                    continue;
                }
                if (job.Snapshot().Status == JobStatus.SelectingClips)
                {
                    job.SelectionFailed(ex is ProcessingException ? ex.Message : "Local clip analysis failed. Transcript is retained. Check the application log.");
                    continue;
                }
                job.Transition(JobStatus.Failed, job.Snapshot().Progress, "Processing failed",
                    ex is ProcessingException ? ex.Message : "Video processing failed. Check disk space, tool configuration, and the application log.");
            }
            finally
            {
                try
                {
                    if (job.Snapshot().Status is JobStatus.Failed || job.Snapshot().Status == JobStatus.Cancelled
                        && (job.IsManual ? job.GetManualPlan() is null : job.Snapshot().SegmentCount == 0)) storage.Delete(job.Id);
                    else storage.DeleteWork(job.Id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Processing cleanup failed for job {JobId}; retention cleanup will retry", job.Id);
                }
                job.SetProcessing(false);
            }
        }
    }
    private async Task SelectAsync(VideoJob job, CancellationToken token)
    {
        if (!job.BeginSelection()) return;
        var snapshot = job.Snapshot();
        var transcript = job.GetTranscript() ?? throw new ProcessingException("Transcript is missing for clip analysis.");
        var result = await clipSelection.SelectAsync(new(transcript, snapshot.OllamaModel,
            snapshot.SelectionSettings ?? throw new ProcessingException("Clip settings are missing."), job.ReportSelection), token);
        await storage.SaveJsonAsync(job.Id, "candidates.json", result, token);
        token.ThrowIfCancellationRequested();
        job.CompleteSelection(result);
        logger.LogInformation("Job {JobId} analyzed: {Count} candidates", job.Id, result.Candidates.Count);
    }
    private async Task RenderAsync(VideoJob job, CancellationToken token)
    {
        if (!job.BeginRender()) return;
        var snapshot = job.Snapshot();
        var source = job.SourcePath ?? throw new ProcessingException("Source video is missing.");
        var staging = Path.Combine(storage.DirectoryFor(job.Id), "work", "render");
        Directory.CreateDirectory(staging);
        var settings = snapshot.RenderSettings ?? throw new ProcessingException("Framing settings are missing.");
        VideoRenderResult result;
        if (job.IsManual)
        {
            var plan = job.GetManualPlan() ?? throw new ProcessingException("Manual ranges are missing.");
            await storage.SaveJsonAsync(job.Id, "manual.json", plan, token);
            result = await generation.RenderManualAsync(source, staging, plan, settings, job.ReportRender, token);
        }
        else
        {
            var selection = job.GetSelection() ?? throw new ProcessingException("Suggestions are missing for rendering.");
            ClipCandidateParser.ValidateSaved(selection, job.GetTranscript() ?? throw new ProcessingException("Transcript is missing."));
            result = await generation.RenderAsync(source, staging, selection, settings, job.ReportRender, token, job.GetTranscript());
        }
        token.ThrowIfCancellationRequested();
        var published = storage.PublishRender(job.Id, staging, result.GenerationId);
        var persisted = false;
        try
        {
            await storage.SaveJsonAsync(job.Id, "renders.json", result, token);
            persisted = true;
            token.ThrowIfCancellationRequested();
            if (!job.CompleteRender(result)) return;
            logger.LogInformation("Job {JobId} rendered: {Count} MP4s", job.Id, result.Clips.Count);
        }
        finally
        {
            // A published manifest must never point to a deleted batch if late cancellation wins.
            if (!persisted) Directory.Delete(published, recursive: true);
        }
    }
    private async Task CleanupAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(token))
        {
            foreach (var job in jobs.Expired())
            {
                if (!job.TryBeginCleanup(DateTimeOffset.UtcNow.AddHours(-options.Value.RetentionHours))) continue;
                try
                {
                    storage.Delete(job.Id);
                    jobs.Remove(job.Id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Could not clean up job {JobId}; will retry", job.Id);
                }
                finally { job.SetProcessing(false); }
            }
        }
    }
}