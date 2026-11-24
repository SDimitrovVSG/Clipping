using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public enum CropStrategy { Center, Manual, Fit }

public sealed record VideoRenderSettings(CropStrategy Strategy = CropStrategy.Center, double HorizontalPosition = 0.5,
    double VerticalPosition = 0.5, CaptionSettings? Captions = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Enum.IsDefined(Strategy) && double.IsFinite(HorizontalPosition) && double.IsFinite(VerticalPosition)
        && HorizontalPosition is >= 0 and <= 1 && VerticalPosition is >= 0 and <= 1 && (Captions is null || Captions.IsValid);
}

public sealed record RenderedClip(Guid Id, string Title, double StartSeconds, double EndSeconds, double DurationSeconds,
    int EngagementScore, long Bytes);
public sealed record VideoRenderResult(Guid GenerationId, VideoRenderSettings Settings, IReadOnlyList<RenderedClip> Clips,
    IReadOnlyList<string>? Warnings = null);

public interface IVideoGenerationService
{
    Task<VideoRenderResult> RenderAsync(string source, string outputDirectory, ClipSelectionResult selection,
        VideoRenderSettings settings, Action<int, int> progress, CancellationToken token, Transcript? transcript = null);
    Task<VideoRenderResult> RenderManualAsync(string source, string outputDirectory, ManualClipPlan plan,
        VideoRenderSettings settings, Action<int, int> progress, CancellationToken token);
}

public sealed class FFmpegVideoGenerationService(IProcessRunner runner, VideoService video, IOptions<LocalOptions> options)
    : IVideoGenerationService
{
    public async Task<VideoRenderResult> RenderAsync(string source, string outputDirectory, ClipSelectionResult selection,
        VideoRenderSettings settings, Action<int, int> progress, CancellationToken token, Transcript? transcript = null)
        => await RenderCoreAsync(source, outputDirectory, selection.Candidates.Select(VideoClipRange.FromCandidate).ToArray(),
            settings, progress, token, selection, transcript);

    public async Task<VideoRenderResult> RenderManualAsync(string source, string outputDirectory, ManualClipPlan plan,
        VideoRenderSettings settings, Action<int, int> progress, CancellationToken token)
    {
        plan.Validate(options.Value.MaxVideoDurationSeconds);
        if (plan.Clips.Count == 0 || settings.Captions?.Enabled == true || settings.Strategy is not (CropStrategy.Center or CropStrategy.Fit))
            throw new ProcessingException("Manual clips require 1-10 ranges and Fill or Fit framing, without transcript captions.");
        return await RenderCoreAsync(source, outputDirectory, VideoClipRange.FromManual(plan), settings, progress, token);
    }

    private async Task<VideoRenderResult> RenderCoreAsync(string source, string outputDirectory, IReadOnlyList<VideoClipRange> ranges,
        VideoRenderSettings settings, Action<int, int> progress, CancellationToken token,
        ClipSelectionResult? selection = null, Transcript? transcript = null)
    {
        if (!settings.IsValid) throw new ProcessingException("Invalid framing settings. Choose center/manual crop or fit, and positions from 0 to 1.");
        var sourceDuration = await video.ProbeAsync(source, token);
        if (ranges.Count == 0 || ranges.Any(c => c.StartSeconds < 0 || c.EndSeconds > sourceDuration
            || !double.IsFinite(c.StartSeconds) || !double.IsFinite(c.EndSeconds) || c.EndSeconds <= c.StartSeconds))
            throw new ProcessingException("Clip ranges are outside the current source video. Restore or analyze the correct source.");
        var clips = new List<RenderedClip>();
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        progress(0, ranges.Count);
        foreach (var candidate in ranges)
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(outputDirectory, candidate.Id.ToString("N") + ".mp4");
            string? subtitleName = null;
            if (settings.Captions?.Enabled == true)
            {
                var speech = selection?.Candidates.Single(c => c.Id == candidate.Id)
                    ?? throw new ProcessingException("Transcript candidates are required for caption rendering.");
                var document = AssCaptions.Create(transcript ?? throw new ProcessingException("Transcript is required for caption rendering."), speech, settings.Captions);
                subtitleName = candidate.Id.ToString("N") + ".ass";
                await File.WriteAllTextAsync(Path.Combine(outputDirectory, subtitleName), document.Ass, new System.Text.UTF8Encoding(false), token);
                foreach (var warning in document.Warnings) warnings.Add(warning);
            }
            await runner.RunAsync(options.Value.FFmpegPath, VideoCommands.Render(source, target, candidate, settings, options.Value.RenderThreads, subtitleName),
                "Vertical clip rendering (FFmpeg)", options.Value.ProcessTimeoutSeconds, token, workingDirectory: outputDirectory);
            if (!File.Exists(target) || new FileInfo(target).Length == 0)
                throw new ProcessingException("FFmpeg did not produce a clip. Check free disk space and the application log.");
            var json = await runner.RunAsync(options.Value.FFprobePath, VideoCommands.ProbeRendered(target),
                "Rendered clip verification (ffprobe)", Math.Min(options.Value.ProcessTimeoutSeconds, 60), token);
            ValidateOutput(json, candidate.DurationSeconds);
            clips.Add(new(candidate.Id, candidate.Title, candidate.StartSeconds, candidate.EndSeconds, candidate.DurationSeconds,
                candidate.EngagementScore, new FileInfo(target).Length));
            progress(clips.Count, ranges.Count);
        }
        return new(Guid.NewGuid(), settings, clips, warnings.ToArray());
    }

    public static void ValidateOutput(string json, double expectedDuration)
    {
        if (!double.IsFinite(expectedDuration) || expectedDuration <= 0)
            throw new ProcessingException("Expected rendered-clip duration must be finite and positive.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var streams = root.GetProperty("streams").EnumerateArray().ToArray();
            var videos = streams.Where(s => s.GetProperty("codec_type").GetString() == "video").ToArray();
            var audios = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio").ToArray();
            if (videos.Length != 1 || audios.Length != 1 || videos[0].GetProperty("codec_name").GetString() != "h264"
                || videos[0].GetProperty("width").GetInt32() != 1080 || videos[0].GetProperty("height").GetInt32() != 1920
                || videos[0].GetProperty("pix_fmt").GetString() != "yuv420p"
                || videos[0].GetProperty("sample_aspect_ratio").GetString() != "1:1"
                || audios[0].GetProperty("codec_name").GetString() != "aac")
                throw new ProcessingException("Rendered output must be 1080x1920 square-pixel H.264/AAC video.");
            foreach (var metadata in new[] { root.GetProperty("format"), videos[0], audios[0] })
            {
                var duration = double.Parse(metadata.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                if (!double.IsFinite(duration) || Math.Abs(duration - expectedDuration) > 0.15)
                    throw new ProcessingException("Rendered audio/video duration does not match the selected range within 150 ms.");
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new ProcessingException("ffprobe returned invalid rendered-clip metadata.", ex);
        }
    }
}