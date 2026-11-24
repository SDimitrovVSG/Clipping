using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Clipping;

public enum JobStatus { Uploading, Queued, Preparing, Downloading, ExtractingAudio, Transcribing, ReadyForClipSelection,
    QueuedForClipSelection, SelectingClips, ReadyForVideoGeneration, QueuedForRendering, RenderingVideos, ReadyForCaptions, ReadyForExport, Failed, Cancelled }
public sealed record JobSnapshot(Guid Id, string SourceName, JobStatus Status, int Progress,
    string Step, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string OllamaModel, string WhisperModel, double? DurationSeconds = null, int SegmentCount = 0,
    int CandidateCount = 0, ClipSelectionSettings? SelectionSettings = null, int RenderedClipCount = 0,
    VideoRenderSettings? RenderSettings = null, bool IsManual = false);

public sealed class VideoJob
{
    private readonly object gate = new();
    private JobSnapshot snapshot;
    public Guid Id => snapshot.Id;
    public string? YouTubeUrl { get; }
    public string? SourcePath { get; set; }
    public CancellationTokenSource Cancellation { get; } = new();
    private Transcript? transcript;
    private ClipSelectionResult? selection;
    private VideoRenderResult? render;
    private ManualClipPlan? manualPlan;
    public bool IsManual => Snapshot().IsManual;
    public ManualClipPlan? GetManualPlan() { lock (gate) return manualPlan; }
    public bool CompleteManual(ManualClipPlan plan)
    {
        lock (gate)
        {
            if (!snapshot.IsManual || snapshot.Status is not (JobStatus.Preparing or JobStatus.Downloading or JobStatus.Uploading)) return false;
            manualPlan = plan;
            snapshot = snapshot with { Status = JobStatus.ReadyForVideoGeneration, DurationSeconds = plan.DurationSeconds,
                Progress = 70, Step = "Video ready. Enter exact clip times and choose framing; no AI or transcript is used.", UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool QueueManualRender(ManualClipPlan plan, VideoRenderSettings settings)
    {
        lock (gate)
        {
            if (!snapshot.IsManual || processing || manualPlan is null || plan.DurationSeconds != manualPlan.DurationSeconds
                || plan.Clips.Count is < 1 or > 10 || settings.Captions?.Enabled == true
                || settings.Strategy is not (CropStrategy.Center or CropStrategy.Fit)
                || !settings.IsValid || snapshot.Status is not (JobStatus.ReadyForVideoGeneration or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport)) return false;
            manualPlan = plan;
            return QueueRender(settings);
        }
    }
    private bool processing;
    public bool IsProcessing { get { lock (gate) return processing; } }
    public void SetProcessing(bool value) { lock (gate) processing = value; }
    public bool TryBeginCleanup(DateTimeOffset threshold)
    {
        lock (gate)
        {
            if (processing || snapshot.Status is not (JobStatus.ReadyForClipSelection or JobStatus.ReadyForVideoGeneration or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport or JobStatus.Failed or JobStatus.Cancelled)
                || snapshot.UpdatedAt >= threshold) return false;
            processing = true;
            return true;
        }
    }
    public void RestoreRender(VideoRenderResult result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.ReadyForVideoGeneration) throw new InvalidOperationException("Cannot restore videos in this state.");
            render = result;
            snapshot = snapshot with { Status = result.Settings.Captions?.Enabled == true ? JobStatus.ReadyForExport : JobStatus.ReadyForCaptions,
                Progress = result.Settings.Captions?.Enabled == true ? 95 : 90, RenderSettings = result.Settings, RenderedClipCount = result.Clips.Count,
                Step = "Saved MP4s restored. Preview or download individually or as ZIP.", UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public Transcript? GetTranscript() { lock (gate) return snapshot.Status is not (JobStatus.Cancelled or JobStatus.Failed) ? transcript : null; }
    public ClipSelectionResult? GetSelection() { lock (gate) return snapshot.Status is JobStatus.ReadyForVideoGeneration or JobStatus.QueuedForRendering or JobStatus.RenderingVideos or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport ? selection : null; }
    public VideoRenderResult? GetRender() { lock (gate) return snapshot.Status is JobStatus.ReadyForCaptions or JobStatus.ReadyForExport ? render : null; }
    public void RestoreSelection(ClipSelectionResult result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.ReadyForClipSelection) throw new InvalidOperationException("Cannot restore suggestions in this state.");
            selection = result;
            snapshot = snapshot with { Status = JobStatus.ReadyForVideoGeneration, Progress = 70, CandidateCount = result.Candidates.Count,
                OllamaModel = result.Model, SelectionSettings = result.Settings, Step = "Saved suggestions restored. Choose crop settings and render.", UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public bool QueueRender(VideoRenderSettings settings)
    {
        lock (gate)
        {
            if (!settings.IsValid || processing || snapshot.Status is not (JobStatus.ReadyForVideoGeneration or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport)
                || (snapshot.IsManual ? manualPlan?.Clips.Count is not > 0 || settings.Captions?.Enabled == true
                    || settings.Strategy is not (CropStrategy.Center or CropStrategy.Fit) : selection is null)) return false;
            render = null;
            snapshot = snapshot with { Status = JobStatus.QueuedForRendering, Progress = 70, Step = "Queued for vertical video rendering",
                Error = null, RenderSettings = settings, RenderedClipCount = 0, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool BeginRender()
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.QueuedForRendering || (snapshot.IsManual ? manualPlan?.Clips.Count is not > 0 : selection is null)) return false;
            snapshot = snapshot with { Status = JobStatus.RenderingVideos,
                Step = snapshot.RenderSettings?.Captions?.Enabled == true ? "Rendering vertical MP4s and word-highlighted captions with FFmpeg" : "Rendering vertical MP4 clips with FFmpeg",
                UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public void ReportRender(int completed, int total)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.RenderingVideos) return;
            snapshot = snapshot with { Progress = 70 + 20 * completed / total,
                Step = $"Rendering {(snapshot.RenderSettings?.Captions?.Enabled == true ? "captioned " : "")}clip {Math.Min(completed + 1, total)} of {total}", UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public bool RenderFailed(string error)
    {
        lock (gate)
        {
            if (snapshot.Status is not (JobStatus.RenderingVideos or JobStatus.QueuedForRendering)) return false;
            snapshot = snapshot with { Status = JobStatus.ReadyForVideoGeneration, Progress = 70, Error = error,
                Step = snapshot.IsManual ? "Manual ranges retained. Fix settings and retry rendering." : "Suggestions retained. Fix rendering setup/settings and retry.", UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool CompleteRender(VideoRenderResult result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.RenderingVideos) return false;
            render = result;
            snapshot = snapshot with { Status = result.Settings.Captions?.Enabled == true ? JobStatus.ReadyForExport : JobStatus.ReadyForCaptions, Progress = result.Settings.Captions?.Enabled == true ? 95 : 90, Error = null,
                RenderedClipCount = result.Clips.Count, Step = "MP4s ready. Preview and download individually or as ZIP.", UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public void RestoreTranscript(Transcript result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.Uploading) throw new InvalidOperationException("Job cannot be restored in this state.");
            transcript = result;
            snapshot = snapshot with { Status = JobStatus.ReadyForClipSelection, Progress = 55, Step = "Saved transcript restored. Ready for local clip analysis.",
                DurationSeconds = result.DurationSeconds, SegmentCount = result.Segments.Count, WhisperModel = result.Model, UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public bool QueueSelection(string model, ClipSelectionSettings settings)
    {
        lock (gate)
        {
            if (processing || snapshot.Status is not (JobStatus.ReadyForClipSelection or JobStatus.ReadyForVideoGeneration or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport) || transcript is null) return false;
            selection = null;
            render = null;
            snapshot = snapshot with { Status = JobStatus.QueuedForClipSelection, Progress = 55, Step = "Queued for local clip analysis", Error = null,
                OllamaModel = model, SelectionSettings = settings, CandidateCount = 0, RenderedClipCount = 0, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool BeginSelection()
    {
        lock (gate)
        {
            if (snapshot.Status is not (JobStatus.ReadyForClipSelection or JobStatus.QueuedForClipSelection) || transcript is null) return false;
            snapshot = snapshot with { Status = JobStatus.SelectingClips, Progress = 55, Step = "Analyzing transcript with local Ollama", Error = null, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public void ReportSelection(int completed, int total)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.SelectingClips) return;
            snapshot = snapshot with { Progress = 55 + 15 * completed / total,
                Step = $"Analyzing transcript window {Math.Min(completed + 1, total)} of {total}", UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public bool SelectionFailed(string error)
    {
        lock (gate)
        {
            if (snapshot.Status is not (JobStatus.SelectingClips or JobStatus.QueuedForClipSelection)) return false;
            snapshot = snapshot with { Status = JobStatus.ReadyForClipSelection, Progress = 55, Step = "Transcript retained. Fix local AI setup/settings and retry analysis.",
                Error = error, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool CompleteSelection(ClipSelectionResult result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.SelectingClips) return false;
            selection = result;
            snapshot = snapshot with { Status = JobStatus.ReadyForVideoGeneration, Progress = 70,
                Step = "Clip suggestions ready. Choose crop settings and render vertical MP4s.", CandidateCount = result.Candidates.Count,
                Error = null, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool Complete(Transcript result)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.Transcribing) return false;
            transcript = result;
            snapshot = snapshot with { Status = JobStatus.ReadyForClipSelection, Progress = 55,
                Step = "Transcription ready for local AI clip analysis.",
                DurationSeconds = result.DurationSeconds, SegmentCount = result.Segments.Count, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public void ReportTranscription(int completed, int total)
    {
        lock (gate)
        {
            if (snapshot.Status != JobStatus.Transcribing) return;
            snapshot = snapshot with { Progress = 25 + 30 * completed / total,
                Step = $"Transcribing audio chunk {Math.Min(completed + 1, total)} of {total}", UpdatedAt = DateTimeOffset.UtcNow };
        }
    }
    public VideoJob(Guid id, string source, string? url, string ollama, string whisper, ClipSelectionSettings? selectionSettings = null, bool isManual = false)
    {
        YouTubeUrl = url;
        var now = DateTimeOffset.UtcNow;
        snapshot = new(id, source, JobStatus.Uploading, 0, "Receiving input", null, now, now, ollama, whisper,
            SelectionSettings: selectionSettings ?? new(3, 15, 60, 30), IsManual: isManual);
    }
    public JobSnapshot Snapshot() { lock (gate) return snapshot; }
    public bool Transition(JobStatus next, int progress, string step, string? error = null)
    {
        lock (gate)
        {
            var allowed = (snapshot.Status, next) switch
            {
                (JobStatus.Uploading, JobStatus.Queued) => true,
                (JobStatus.Queued, JobStatus.Preparing) => true,
                (JobStatus.Preparing, JobStatus.Downloading or JobStatus.ExtractingAudio) => true,
                (JobStatus.Downloading, JobStatus.ExtractingAudio) => true,
                (JobStatus.ExtractingAudio, JobStatus.Transcribing) => true,
                (JobStatus.Uploading or JobStatus.Queued or JobStatus.Preparing or JobStatus.Downloading or JobStatus.ExtractingAudio or JobStatus.Transcribing, JobStatus.Failed) => true,
                (JobStatus.Uploading or JobStatus.Queued or JobStatus.Preparing or JobStatus.Downloading or JobStatus.ExtractingAudio or JobStatus.Transcribing
                    or JobStatus.ReadyForClipSelection or JobStatus.QueuedForClipSelection or JobStatus.SelectingClips or JobStatus.ReadyForVideoGeneration
                    or JobStatus.QueuedForRendering or JobStatus.RenderingVideos or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport, JobStatus.Cancelled) => true,
                _ => false
            };
            if (!allowed) return false;
            snapshot = snapshot with { Status = next, Progress = Math.Clamp(progress, 0, 100), Step = step, Error = error, UpdatedAt = DateTimeOffset.UtcNow };
            return true;
        }
    }
    public bool Cancel()
    {
        if (!Transition(JobStatus.Cancelled, Snapshot().Progress, "Cancelled")) return false;
        Cancellation.Cancel();
        return true;
    }
}

public sealed class JobStore(IOptions<LocalOptions> options)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, VideoJob> jobs = new();
    private readonly Channel<VideoJob> queue = Channel.CreateBounded<VideoJob>(new BoundedChannelOptions(16)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    public ChannelReader<VideoJob> Reader => queue.Reader;
    public VideoJob? Create(string source, string? url, string ollama, string whisper, ClipSelectionSettings? selectionSettings = null, bool isManual = false)
    {
        lock (gate)
        {
            if (jobs.Count >= options.Value.MaxJobs) return null;
            var job = new VideoJob(Guid.NewGuid(), source, url, ollama, whisper, selectionSettings ?? options.Value.ClipSelection, isManual);
            jobs.Add(job.Id, job);
            return job;
        }
    }
    public VideoJob? Find(Guid id) { lock (gate) return jobs.GetValueOrDefault(id); }
    public VideoJob? RestoreManual(Guid id, ManualClipPlan plan, string source, VideoRenderResult? render)
    {
        lock (gate)
        {
            if (jobs.ContainsKey(id) || jobs.Count >= options.Value.MaxJobs) return null;
            var job = new VideoJob(id, "Restored manual video", null, "", "", isManual: true) { SourcePath = source };
            job.CompleteManual(plan);
            if (render is not null) job.RestoreRender(render);
            jobs.Add(id, job);
            return job;
        }
    }
    public JobSnapshot[] List() { lock (gate) return jobs.Values.Select(j => j.Snapshot()).OrderByDescending(j => j.CreatedAt).ToArray(); }
    public bool Enqueue(VideoJob job) => queue.Writer.TryWrite(job);
    public VideoJob? Restore(Guid id, Transcript transcript, string sourcePath, string ollama, ClipSelectionSettings settings, ClipSelectionResult? selection = null, VideoRenderResult? render = null)
    {
        lock (gate)
        {
            if (jobs.ContainsKey(id) || jobs.Count >= options.Value.MaxJobs) return null;
            var job = new VideoJob(id, "Restored video", null, ollama, transcript.Model, settings) { SourcePath = sourcePath };
            job.RestoreTranscript(transcript);
            if (selection is not null) job.RestoreSelection(selection);
            if (render is not null) job.RestoreRender(render);
            jobs.Add(id, job);
            return job;
        }
    }
    public VideoJob[] Expired()
    {
        var threshold = DateTimeOffset.UtcNow.AddHours(-options.Value.RetentionHours);
        lock (gate)
            return jobs.Values.Where(j => !j.IsProcessing && j.Snapshot() is { Status: JobStatus.ReadyForClipSelection or JobStatus.ReadyForVideoGeneration or JobStatus.ReadyForCaptions or JobStatus.ReadyForExport or JobStatus.Failed or JobStatus.Cancelled } state
                && state.UpdatedAt < threshold).ToArray();
    }
    public void Remove(Guid id) { lock (gate) jobs.Remove(id); }
}