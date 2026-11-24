using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;

namespace Clipping;

public static class FoundationEndpoints
{
    public static void MapFoundationEndpoints(this WebApplication app)
    {
        app.MapGet("/api/system/status", (DependencyChecker checker, CancellationToken token) => checker.CheckAsync(token));
        app.MapGet("/api/jobs", (JobStore jobs) => jobs.List());
        app.MapGet("/api/jobs/{id:guid}", (Guid id, JobStore jobs) =>
            jobs.Find(id) is { } job ? Results.Ok(job.Snapshot()) : Results.NotFound());
        app.MapPost("/api/jobs/{id:guid}/cancel", (Guid id, JobStore jobs) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            return job.Cancel() ? Results.Ok(job.Snapshot()) : Results.Conflict(new { message = "This job cannot be cancelled in its current state." });
        });
        app.MapGet("/api/jobs/{id:guid}/download-all", async (Guid id, Guid generation, bool? validateOnly, JobStore jobs,
            ClipExportService export, JobStorage storage, ILoggerFactory loggers, CancellationToken token) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            var result = job.GetRender();
            if (result is null) return Results.Conflict(new { message = "Rendered videos are not available in this job state." });
            if (result.GenerationId != generation) return Results.NotFound();
            try
            {
                if (validateOnly == true)
                {
                    foreach (var clip in result.Clips)
                    {
                        var path = storage.RenderedPath(id, generation, clip.Id);
                        if (path is null || new FileInfo(path).Length != clip.Bytes)
                            throw new ProcessingException("A rendered MP4 is missing, unsafe or changed. Render the suggestions again.");
                    }
                    return Results.Ok(new { ready = true });
                }
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, job.Cancellation.Token);
                var stream = await export.CreateAsync(id, result, cancellation.Token);
                if (stream is null) return Results.Problem("Two ZIP exports are already being prepared. Retry shortly.", statusCode: 429);
                if (job.GetRender()?.GenerationId != generation)
                {
                    await stream.DisposeAsync();
                    return Results.Conflict(new { message = "This job changed while preparing the ZIP. Refresh results and retry." });
                }
                return Results.File(stream, "application/zip", fileDownloadName: $"shorts-{id:N}.zip");
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested && !token.IsCancellationRequested)
            {
                loggers.CreateLogger("Export").LogInformation("ZIP preparation cancelled for job {JobId}", id);
                return Results.Conflict(new { message = "This job was cancelled while preparing the ZIP." });
            }
            catch (Exception ex) when (ex is ProcessingException or IOException or UnauthorizedAccessException)
            {
                loggers.CreateLogger("Export").LogWarning(ex, "ZIP export failed for job {JobId}", id);
                return Results.Problem(ex is ProcessingException ? ex.Message : "ZIP export could not be prepared. Check disk space and the application log.",
                    statusCode: ex is ProcessingException or FileNotFoundException or DirectoryNotFoundException ? 410 : 500);
            }
        });
        app.MapPost("/api/jobs", (HttpRequest request, JobStore jobs, JobStorage storage,
            IOptions<LocalOptions> settings, ILoggerFactory loggers, CancellationToken token) =>
            CreateAsync(request, jobs, storage, settings, loggers, token));
        app.MapPost("/api/manual-jobs", (HttpRequest request, JobStore jobs, JobStorage storage,
            IOptions<LocalOptions> settings, ILoggerFactory loggers, CancellationToken token) =>
            CreateAsync(request, jobs, storage, settings, loggers, token, true));
        app.MapManualEndpoints();
        app.MapPost("/api/jobs/{id:guid}/render", (Guid id, VideoRenderSettings input, JobStore jobs, ILoggerFactory loggers) =>
        {
            if (!input.IsValid)
            {
                loggers.CreateLogger("Rendering").LogWarning("Invalid crop settings for {JobId}", id);
                return Results.Problem("Choose valid crop positions (0-1), caption font (Arial/Segoe UI/Verdana), size 32-80, #RRGGBB colors and top/center/bottom position.", statusCode: 400);
            }
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            if (!job.QueueRender(input)) return Results.Conflict(new { message = "Wait for an idle job with ready clip suggestions before rendering." });
            if (!jobs.Enqueue(job))
            {
                job.RenderFailed("Processing queue is full. Retry rendering later.");
                return Results.Problem("Processing queue is full. Suggestions are retained.", statusCode: 429);
            }
            return Results.Accepted($"/api/jobs/{id}", job.Snapshot());
        });
        app.MapGet("/api/jobs/{id:guid}/clips", (Guid id, JobStore jobs) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            return job.GetRender() is { } render ? Results.Ok(render)
                : Results.Conflict(new { message = "Rendered videos are not available in this job state." });
        });
        app.MapGet("/api/jobs/{id:guid}/clips/{clipId:guid}/download", (Guid id, Guid clipId, Guid generation,
            bool? preview, JobStore jobs, JobStorage storage, ILoggerFactory loggers) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            var result = job.GetRender();
            if (result is null) return Results.Conflict(new { message = "Rendered videos are not available in this job state." });
            var clip = result.Clips.FirstOrDefault(c => c.Id == clipId);
            if (result.GenerationId != generation || clip is null) return Results.NotFound();
            FileStream? stream = null;
            try
            {
                var path = storage.RenderedPath(id, generation, clipId)
                    ?? throw new ProcessingException("Rendered file is missing or unsafe. Render the suggestions again.");
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
                if (stream.Length != clip.Bytes)
                {
                    stream.Dispose();
                    throw new ProcessingException("Rendered file changed since verification. Render the suggestions again.");
                }
                if (job.GetRender()?.GenerationId != generation)
                {
                    stream.Dispose();
                    return Results.Conflict(new { message = "This job changed. Refresh results and retry." });
                }
                return Results.File(stream, "video/mp4", fileDownloadName: preview == true ? null : $"short-{clipId:N}.mp4", enableRangeProcessing: true);
            }
            catch (Exception ex) when (ex is ProcessingException or IOException or UnauthorizedAccessException)
            {
                stream?.Dispose();
                loggers.CreateLogger("Rendering").LogWarning(ex, "MP4 download failed for job {JobId}, clip {ClipId}", id, clipId);
                return Results.Problem(ex is ProcessingException ? ex.Message : "Rendered file could not be read. Check the application log.",
                    statusCode: ex is ProcessingException or FileNotFoundException or DirectoryNotFoundException ? 410 : 500);
            }
        });
        app.MapGet("/api/saved-transcripts", (JobStorage storage) => storage.ListSaved());
        app.MapPost("/api/saved-transcripts/{id:guid}/restore", RestoreAsync).RequireRateLimiting("saved-restoration");
        app.MapPost("/api/jobs/{id:guid}/select-clips", (Guid id, SelectionInput input, JobStore jobs,
            IOptions<LocalOptions> options, ILoggerFactory loggers) =>
        {
            var model = input.OllamaModel?.Trim() ?? options.Value.OllamaModel;
            if (!input.Settings.IsValid || !InputValidation.IsModelName(model))
            {
                loggers.CreateLogger("ClipSelection").LogWarning("Invalid clip selection settings for {JobId}", id);
                return Results.Problem("Choose a local model, 1-10 clips, and durations between 5 and 180 seconds (minimum <= preferred <= maximum).", statusCode: 400);
            }
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            if (!job.QueueSelection(model, input.Settings)) return Results.Conflict(new { message = "Wait for this job to become idle with a ready transcript before retrying analysis." });
            if (!jobs.Enqueue(job))
            {
                job.SelectionFailed("The processing queue is full. Retry analysis later.");
                return Results.Problem("The processing queue is full. Transcript is retained.", statusCode: 429);
            }
            return Results.Accepted($"/api/jobs/{id}", job.Snapshot());
        });
        app.MapGet("/api/jobs/{id:guid}/candidates", (Guid id, JobStore jobs) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            return job.GetSelection() is { } selection ? Results.Ok(selection)
                : Results.Conflict(new { message = "Clip candidates are not available in this job state." });
        });
        app.MapGet("/api/jobs/{id:guid}/transcript", (Guid id, JobStore jobs) =>
        {
            var job = jobs.Find(id);
            if (job is null) return Results.NotFound();
            return job.GetTranscript() is { } transcript ? Results.Ok(transcript)
                : Results.Conflict(new { message = "The transcript is not available in this job state." });
        });
    }

    private static async Task<IResult> RestoreAsync(Guid id, SelectionInput input, JobStore jobs, JobStorage storage,
        IOptions<LocalOptions> options, IProcessRunner runner, ILoggerFactory loggers, CancellationToken token)
    {
        var logger = loggers.CreateLogger("SavedTranscript");
        var model = input.OllamaModel?.Trim() ?? options.Value.OllamaModel;
        if (!input.Settings.IsValid || !InputValidation.IsModelName(model))
        {
            logger.LogWarning("Invalid settings for saved transcript restore {JobId}", id);
            return Results.Problem("Invalid local model or clip duration/count settings.", statusCode: 400);
        }
        if (jobs.Find(id) is not null) return Results.Conflict(new { message = "This job is already tracked in this session." });
        try
        {
            var saved = await storage.ReadSavedAsync(id, options.Value.MaxVideoDurationSeconds, token);
            if (saved is null) return Results.NotFound();
            var selection = input.RestoreCandidates || input.RestoreVideos ? await storage.ReadSavedSelectionAsync(id, saved.Value.Transcript, token) : null;
            var render = input.RestoreVideos ? await storage.ReadSavedRenderAsync(id, selection!, token) : null;
            if (render is not null)
            {
                foreach (var clip in render.Clips)
                {
                    var path = storage.RenderedPath(id, render.GenerationId, clip.Id)
                        ?? throw new ProcessingException("Saved MP4 disappeared during restore. Render the suggestions again.");
                    var metadata = await runner.RunAsync(options.Value.FFprobePath, VideoCommands.ProbeRendered(path),
                        "Saved MP4 verification (ffprobe)", Math.Min(options.Value.ProcessTimeoutSeconds, 60), token);
                    FFmpegVideoGenerationService.ValidateOutput(metadata, clip.DurationSeconds);
                }
            }
            var job = jobs.Restore(id, saved.Value.Transcript, saved.Value.SourcePath, model, input.Settings, selection, render);
            if (job is null) return Results.Problem("Job already restored or job capacity reached.", statusCode: 409);
            logger.LogInformation("Restored saved transcript for job {JobId}", id);
            return Results.Accepted($"/api/jobs/{id}", job.Snapshot());
        }
        catch (Exception ex) when (ex is JsonException or ProcessingException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Saved transcript restore failed for {JobId}", id);
            return Results.Problem(ex is ProcessingException ? ex.Message : "Saved transcript could not be read or validated. Check its contents and the application log.", statusCode: 400);
        }
    }

    private static async Task<IResult> CreateAsync(HttpRequest request, JobStore jobs, JobStorage storage,
        IOptions<LocalOptions> settings, ILoggerFactory loggers, CancellationToken token, bool manual = false)
    {
        var logger = loggers.CreateLogger("JobUpload");
        if (request.ContentLength > settings.Value.MaxUploadBytes + 1024 * 1024)
            return Results.Problem("The request exceeds the configured upload limit and multipart allowance.", statusCode: 413);
        if (!request.HasFormContentType || !request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return Results.Problem("Send multipart/form-data containing a video file or YouTube URL.", statusCode: 415);
        VideoJob? job = null;
        var stored = false;
        try
        {
            var form = await request.ReadFormAsync(token);
            if (form["authorized"].ToString() != "true")
                throw new ArgumentException("Confirm that you own or are authorized to use this video.");
            var url = form["youtubeUrl"].ToString().Trim();
            if (form.Files.Count > 1 || (url.Length > 0) == (form.Files.Count == 1))
                throw new ArgumentException("Provide exactly one YouTube URL or one video file.");
            var options = settings.Value;
            double Number(string name, double fallback) => string.IsNullOrWhiteSpace(form[name].ToString()) ? fallback
                : double.TryParse(form[name].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
                : throw new ArgumentException("Clip settings must be valid numbers.");
            var count = Number("numberOfClips", options.ClipSelection.NumberOfClips);
            if (!double.IsFinite(count) || count != Math.Truncate(count) || count is < 1 or > 10)
                throw new ArgumentException("Choose between 1 and 10 clips.");
            var clipSettings = new ClipSelectionSettings((int)count,
                Number("minClipDurationSeconds", options.ClipSelection.MinClipDurationSeconds),
                Number("maxClipDurationSeconds", options.ClipSelection.MaxClipDurationSeconds),
                Number("preferredClipDurationSeconds", options.ClipSelection.PreferredClipDurationSeconds));
            if (!clipSettings.IsValid) throw new ArgumentException("Clip durations must be between 5 and 180 seconds, with minimum <= preferred <= maximum.");
            var ollama = form["ollamaModel"].ToString().Trim();
            var whisper = form["whisperModel"].ToString();
            if (ollama.Length == 0) ollama = options.OllamaModel;
            if (whisper.Length == 0) whisper = options.DefaultWhisperModel;
            if (!manual && (!InputValidation.IsModelName(ollama) || !options.WhisperModels.ContainsKey(whisper)))
                throw new ArgumentException("Select a configured Whisper model and a valid local Ollama model name (no cloud models).");
            string? normalizedUrl = url.Length > 0 ? InputValidation.NormalizeYouTubeUrl(url) : null;
            var file = form.Files.SingleOrDefault();
            var extension = file is null ? null : InputValidation.ValidateFileName(file.FileName, file.Length, options.MaxUploadBytes);
            job = jobs.Create(file is null ? "YouTube video" : "Uploaded video", normalizedUrl,
                manual ? "" : ollama, manual ? "" : whisper, clipSettings, manual);
            if (job is null) return Results.Problem("Job capacity reached. Wait for retained jobs to expire.", statusCode: 429);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, job.Cancellation.Token);
            if (file is not null) job.SourcePath = await storage.SaveAsync(job.Id, file, extension!, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!job.Transition(JobStatus.Queued, 5, "Queued for input preparation"))
                return Results.Conflict(new { message = "The job was cancelled before it could be queued." });
            if (!jobs.Enqueue(job))
            {
                job.Transition(JobStatus.Failed, 0, "Queue full", "The processing queue is full. Please retry later.");
                return Results.Problem("The processing queue is full. Please retry later.", statusCode: 429);
            }
            stored = true;
            logger.LogInformation("Accepted job {JobId}", job.Id);
            return Results.Accepted($"/api/jobs/{job.Id}", job.Snapshot());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            logger.LogWarning("Input rejected: {Reason}", ex.Message);
            job?.Transition(JobStatus.Failed, 0, "Input rejected", "Invalid uploaded video.");
            return Results.Problem(ex.Message, statusCode: 400);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || job?.Cancellation.IsCancellationRequested == true)
        {
            job?.Cancel();
            logger.LogInformation("Input receiving cancelled for {JobId}", job?.Id);
            if (token.IsCancellationRequested) throw;
            return Results.Conflict(new { message = "Upload cancelled." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not store uploaded video for {JobId}", job?.Id);
            job?.Transition(JobStatus.Failed, 0, "Storage failed", "Could not store the upload. Check free disk space and the application log.");
            return Results.Problem("Could not store the upload. Check free disk space and the application log.", statusCode: 500);
        }
        finally
        {
            if (!stored && job is not null)
            {
                try { storage.Delete(job.Id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Upload cleanup failed for {JobId}; retention cleanup will retry", job.Id);
                }
            }
        }
    }
}