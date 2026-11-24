using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public static class ManualEndpoints
{
    public static void MapManualEndpoints(this WebApplication app)
    {
        app.MapGet("/api/manual-system/status", async (IOptions<LocalOptions> settings, ProcessRunner runner, CancellationToken token) =>
        {
            var options = settings.Value;
            var ffmpeg = runner.ProbeAsync(options.FFmpegPath, "-version", token);
            var ffprobe = runner.ProbeAsync(options.FFprobePath, "-version", token);
            var downloader = runner.ProbeAsync(options.YtDlpPath, "--version", token);
            var deno = runner.ProbeAsync(options.DenoPath, "--version", token);
            await Task.WhenAll(ffmpeg, ffprobe, downloader, deno);
            return Results.Ok(new { options.MaxUploadBytes, options.MaxVideoDurationSeconds,
                renderingReady = ffmpeg.Result.Available && ffprobe.Result.Available,
                youTubeReady = ffmpeg.Result.Available && ffprobe.Result.Available && downloader.Result.Available && deno.Result.Available });
        });
        app.MapGet("/api/manual-jobs/{id:guid}/ranges", (Guid id, JobStore jobs) =>
            jobs.Find(id) is { IsManual: true } job && job.GetManualPlan() is { } plan
                ? Results.Ok(plan) : Results.NotFound());
        app.MapPost("/api/manual-jobs/{id:guid}/render", (Guid id, ManualRenderInput input, JobStore jobs,
            IOptions<LocalOptions> options, ILoggerFactory loggers) =>
        {
            var job = jobs.Find(id);
            if (job is not { IsManual: true }) return Results.NotFound();
            try
            {
                if (input.Settings is null || !input.Settings.IsValid || input.Settings.Captions?.Enabled == true
                    || input.Settings.Strategy is not (CropStrategy.Center or CropStrategy.Fit))
                    throw new ArgumentException("Choose Fill 9:16 or Fit full video with black bars. Manual mode does not use transcript captions.");
                if (job.GetManualPlan() is not { } current) return Results.Conflict(new { message = "Wait for video preparation to finish." });
                var plan = ManualClipPlan.Create(current.DurationSeconds, input.Clips, options.Value.MaxVideoDurationSeconds);
                if (!job.QueueManualRender(plan, input.Settings)) return Results.Conflict(new { message = "Wait for this manual job to become idle before rendering." });
                if (!jobs.Enqueue(job))
                {
                    job.RenderFailed("The processing queue is full. Manual ranges are retained; retry later.");
                    return Results.Problem("The processing queue is full. Retry later.", statusCode: 429);
                }
                return Results.Accepted($"/api/jobs/{id}", job.Snapshot());
            }
            catch (Exception ex) when (ex is ArgumentException or ProcessingException)
            {
                loggers.CreateLogger("ManualClips").LogWarning("Manual ranges rejected for {JobId}: {Reason}", id, ex.Message);
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });
        app.MapGet("/api/saved-manual", (JobStorage storage) => storage.ListManual());
        app.MapPost("/api/saved-manual/{id:guid}/restore", async (Guid id, ManualRestoreInput input, JobStore jobs,
            JobStorage storage, IOptions<LocalOptions> options, IProcessRunner runner, ILoggerFactory loggers, CancellationToken token) =>
        {
            if (jobs.Find(id) is not null) return Results.Conflict(new { message = "This job is already tracked in this session." });
            try
            {
                var saved = await storage.ReadManualAsync(id, options.Value.MaxVideoDurationSeconds, token);
                if (saved is null) return Results.NotFound();
                var render = input.RestoreVideos ? await storage.ReadManualRenderAsync(id, saved.Value.Plan, token) : null;
                if (render is not null)
                    foreach (var clip in render.Clips)
                    {
                        var path = storage.RenderedPath(id, render.GenerationId, clip.Id)
                            ?? throw new ProcessingException("Saved manual MP4 is missing. Restore source and render again.");
                        var metadata = await runner.RunAsync(options.Value.FFprobePath, VideoCommands.ProbeRendered(path),
                            "Saved MP4 verification (ffprobe)", Math.Min(options.Value.ProcessTimeoutSeconds, 60), token);
                        FFmpegVideoGenerationService.ValidateOutput(metadata, clip.DurationSeconds);
                    }
                var job = jobs.RestoreManual(id, saved.Value.Plan, saved.Value.SourcePath, render);
                return job is null ? Results.Conflict(new { message = "Job already restored or capacity reached." })
                    : Results.Accepted($"/api/jobs/{id}", job.Snapshot());
            }
            catch (Exception ex) when (ex is JsonException or ProcessingException or IOException or UnauthorizedAccessException)
            {
                loggers.CreateLogger("ManualClips").LogWarning(ex, "Manual restore failed for {JobId}", id);
                return Results.Problem(ex is ProcessingException ? ex.Message : "Saved manual video could not be read. Check the application log.", statusCode: 400);
            }
        }).RequireRateLimiting("saved-restoration");
    }
}

public sealed record ManualRestoreInput(bool RestoreVideos = false);