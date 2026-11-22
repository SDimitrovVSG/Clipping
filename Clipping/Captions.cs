using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Clipping;

public enum CaptionPosition { Top, Center, Bottom }

public sealed record CaptionSettings(bool Enabled = false, string FontFamily = "Arial", int FontSize = 64,
    string TextColor = "#FFFFFF", string HighlightColor = "#FFFF00", CaptionPosition Position = CaptionPosition.Bottom)
{
    public static IReadOnlyList<string> Fonts { get; } = Array.AsReadOnly(new[] { "Arial", "Segoe UI", "Verdana" });
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Fonts.Contains(FontFamily, StringComparer.Ordinal) && FontSize is >= 32 and <= 80
        && Enum.IsDefined(Position) && ValidColor(TextColor) && ValidColor(HighlightColor);
    private static bool ValidColor(string? color) => color is not null && Regex.IsMatch(color, @"\A#[0-9A-Fa-f]{6}\z");
}

public sealed record CaptionDocument(string Ass, IReadOnlyList<string> Warnings);

public static class AssCaptions
{
    private sealed record Word(int Start, int End, string Text);
    public static string Color(string rgb) => "&H" + rgb[5..7] + rgb[3..5] + rgb[1..3] + "&";
    public static string Time(int centiseconds) => $"{centiseconds / 360000}:{centiseconds / 6000 % 60:00}:{centiseconds / 100 % 60:00}.{centiseconds % 100:00}";

    public static CaptionDocument Create(Transcript transcript, ClipCandidate clip, CaptionSettings settings)
    {
        if (!settings.IsValid || !settings.Enabled) throw new ProcessingException("Choose enabled captions, an approved font, size 32-80, #RRGGBB colors and a valid position.");
        TranscriptValidation.Validate(transcript, 14400);
        if (!double.IsFinite(clip.StartSeconds) || !double.IsFinite(clip.EndSeconds) || clip.StartSeconds < 0
            || clip.EndSeconds > transcript.DurationSeconds || clip.EndSeconds <= clip.StartSeconds || clip.StartSegment < 0
            || clip.EndSegment < clip.StartSegment || clip.EndSegment >= transcript.Segments.Count)
            throw new ProcessingException("Caption clip range is outside the transcript.");
        var words = new List<Word>();
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var limit = (int)Math.Floor(clip.DurationSeconds * 100);
        foreach (var segment in transcript.Segments.Skip(clip.StartSegment).Take(clip.EndSegment - clip.StartSegment + 1))
        {
            var parts = Regex.Split(segment.Text.Trim(), @"\s+");
            if (parts.Length != 1)
                throw new ProcessingException("Word highlighting requires word-oriented transcript segments. This transcript contains untimed multi-word segments; transcribe again with whisper.cpp word output. No word timings were invented.");
            var start = Math.Max(0, (int)Math.Floor((segment.StartSeconds - clip.StartSeconds) * 100));
            var end = Math.Min(limit, (int)Math.Floor((segment.EndSeconds - clip.StartSeconds) * 100));
            if (end <= start)
            {
                warnings.Add("Some zero-duration/sub-centisecond transcript words cannot be highlighted in ASS and were omitted. Review transcription timing.");
                continue;
            }
            var text = Escape(parts[0]);
            if (Width(text, settings.FontSize) > 900)
                throw new ProcessingException("A caption word is too wide for the safe area. Lower the caption font size or correct that transcript word.");
            words.Add(new(start, end, text));
        }
        if (words.Count == 0) throw new ProcessingException("No timed words are available for captions in this clip.");
        var y = settings.Position switch { CaptionPosition.Top => 420, CaptionPosition.Center => 960, _ => 1500 };
        var ass = new StringBuilder("[Script Info]\nScriptType: v4.00+\nPlayResX: 1080\nPlayResY: 1920\nWrapStyle: 2\nScaledBorderAndShadow: yes\n\n[V4+ Styles]\n");
        ass.Append("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n");
        ass.Append(CultureInfo.InvariantCulture, $"Style: Default,{settings.FontFamily},{settings.FontSize},{Color(settings.TextColor)},{Color(settings.HighlightColor)},&H00000000,&H80000000,-1,0,0,0,100,100,0,0,1,4,2,5,90,90,250,1\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
        for (var first = 0; first < words.Count;)
        {
            var last = first + 1;
            while (last < words.Count && last - first < 3 && words[last].Start - words[last - 1].End <= 75
                && !Regex.IsMatch(words[last - 1].Text, @"[.!?。！？][""'”’)]*$")) last++;
            for (var active = first; active < last; active++)
            {
                var word = words[active];
                var end = active + 1 < words.Count ? Math.Min(word.End, words[active + 1].Start) : word.End;
                if (end < word.End) warnings.Add("Overlapping transcript word intervals were clipped at the next word start for a single active highlight.");
                if (end <= word.Start) continue;
                ass.Append($"Dialogue: 0,{Time(word.Start)},{Time(end)},Default,,0,0,0,,{{\\an5\\pos(540,{y})\\q2}}");
                var width = 0d;
                for (var index = first; index < last; index++)
                {
                    var nextWidth = Width(words[index].Text, settings.FontSize);
                    if (index > first)
                    {
                        if (width + settings.FontSize + nextWidth > 900) { ass.Append(@"\N"); width = 0; }
                        else { ass.Append(' '); width += settings.FontSize; }
                    }
                    ass.Append("{\\1c" + Color(index == active ? settings.HighlightColor : settings.TextColor) + "}");
                    ass.Append(words[index].Text);
                    width += nextWidth;
                }
                ass.Append('\n');
            }
            first = last;
        }
        warnings.Add("Captions follow Whisper word estimates (ASS precision: 10 ms). Review spelling, timing and platform safe areas before publishing.");
        return new(ass.ToString(), warnings.ToArray());
    }

    // ASS has no reliable literal escape for all override delimiters; use visual equivalents for untrusted text.
    private static string Escape(string text) => text.Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝')
        .Replace('\r', ' ').Replace('\n', ' ');
    private static double Width(string text, int size) => text.EnumerateRunes().Sum(r =>
        r.Value is 'W' or 'M' or 'w' or 'm' or '@' or '%' ? 1.1 * size : r.IsAscii ? 0.8 * size : 1.1 * size);
}