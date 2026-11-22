using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed class VideoService(IProcessRunner runner, IOptions<LocalOptions> settings)
{
    public async Task<double> ProbeAsync(string source, CancellationToken token)
    {
        var json = await runner.RunAsync(settings.Value.FFprobePath, VideoCommands.Probe(source),
            "Video inspection (ffprobe)", Math.Min(settings.Value.ProcessTimeoutSeconds, 60), token);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var streams = root.GetProperty("streams").EnumerateArray().ToArray();
            if (!streams.Any(s => s.GetProperty("codec_type").GetString() == "video"
                    && s.GetProperty("width").GetInt32() > 0 && s.GetProperty("height").GetInt32() > 0
                    && (!s.TryGetProperty("disposition", out var disposition)
                        || !disposition.TryGetProperty("attached_pic", out var attached) || attached.GetInt32() == 0))
                || !streams.Any(s => s.GetProperty("codec_type").GetString() == "audio"))
                throw new ProcessingException("The source must contain both a video track and an audio track.");
            var value = root.GetProperty("format").GetProperty("duration").GetString();
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                || !double.IsFinite(duration) || duration <= 0 || duration > settings.Value.MaxVideoDurationSeconds)
                throw new ProcessingException($"Video duration must be between 0 and {settings.Value.MaxVideoDurationSeconds} seconds.");
            return duration;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ProcessingException("ffprobe returned invalid video metadata. Check the input file and tool version.", ex);
        }
    }

    public async Task<string> ExtractAudioAsync(string source, string work, double duration, CancellationToken token)
    {
        var target = Path.Combine(work, "audio.wav");
        await runner.RunAsync(settings.Value.FFmpegPath, VideoCommands.ExtractAudio(source, target, duration),
            "Audio extraction (FFmpeg)", settings.Value.ProcessTimeoutSeconds, token);
        if (!File.Exists(target) || new FileInfo(target).Length <= 44)
            throw new ProcessingException("FFmpeg did not produce usable audio.");
        return target;
    }
}