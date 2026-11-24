using System.Globalization;

namespace Clipping;

public static class VideoCommands
{
    public static string CropFilter(VideoRenderSettings settings)
    {
        if (!settings.IsValid) throw new ArgumentException("Invalid crop settings.", nameof(settings));
        if (settings.Strategy == CropStrategy.Fit)
            return "scale=trunc(iw*sar/2)*2:ih,setsar=1,scale=1080:1920:force_original_aspect_ratio=decrease:force_divisible_by=2,"
                + "pad=1080:1920:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps=30";
        var x = settings.Strategy == CropStrategy.Center ? 0.5 : settings.HorizontalPosition;
        var y = settings.Strategy == CropStrategy.Center ? 0.5 : settings.VerticalPosition;
        return "scale=trunc(iw*sar/2)*2:ih,setsar=1,scale=1080:1920:force_original_aspect_ratio=increase:force_divisible_by=2,"
            + $"crop=1080:1920:trunc((iw-ow)*{Number(x)}/2)*2:trunc((ih-oh)*{Number(y)}/2)*2,setsar=1,fps=30";
    }
    public static string[] Render(string source, string output, ClipCandidate clip, VideoRenderSettings settings, int threads, string? subtitleName = null) =>
        Render(source, output, VideoClipRange.FromCandidate(clip), settings, threads, subtitleName);
    public static string[] Render(string source, string output, VideoClipRange clip, VideoRenderSettings settings, int threads, string? subtitleName = null) =>
        ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-ss", Number(clip.StartSeconds), "-protocol_whitelist", "file,pipe",
         "-i", source, "-t", Number(clip.DurationSeconds), "-map", "0:V:0", "-map", "0:a:0", "-sn", "-dn",
         "-vf", CropFilter(settings) + (subtitleName is null ? "" : ",ass=filename=" + SafeSubtitleName(subtitleName)), "-af", "aresample=48000:async=1:first_pts=0,apad", "-c:v", "libx264", "-preset", "veryfast",
         "-crf", "20", "-threads", threads.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k",
         "-map_metadata", "-1", "-map_chapters", "-1", "-movflags", "+faststart", output];
    private static string SafeSubtitleName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-f0-9]{32}\.ass\z")
        ? name : throw new ArgumentException("Subtitle filename must be a generated GUID basename.", nameof(name));
    public static string[] ProbeRendered(string source) => ["-v", "error", "-protocol_whitelist", "file,pipe", "-show_entries",
        "format=duration:stream=codec_type,codec_name,width,height,pix_fmt,sample_aspect_ratio,duration", "-of", "json", source];
    public static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    public static string[] Probe(string source) => ["-v", "error", "-protocol_whitelist", "file,pipe", "-show_entries",
        "format=duration:stream=codec_type,width,height:stream_disposition=attached_pic", "-of", "json", source];
    public static string[] ExtractAudio(string source, string output, double duration) =>
        ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-protocol_whitelist", "file,pipe", "-i", source,
         "-map", "0:a:0", "-vn", "-af", "aresample=16000:async=1:first_pts=0,apad", "-t", Number(duration),
         "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", output];
    public static string[] AudioChunk(string source, string output, double start, double duration) =>
        ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-ss", Number(start), "-protocol_whitelist", "file,pipe",
         "-i", source, "-t", Number(duration), "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", output];
    public static string[] Merge(string video, string? audio, string output) => audio is null
        ? ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-protocol_whitelist", "file,pipe", "-i", video,
           "-map", "0:v:0", "-map", "0:a:0", "-c", "copy", output]
        : ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-protocol_whitelist", "file,pipe", "-i", video,
           "-protocol_whitelist", "file,pipe", "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", output];
}