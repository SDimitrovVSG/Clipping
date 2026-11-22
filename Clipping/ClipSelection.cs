namespace Clipping;

public sealed record ClipSelectionSettings(int NumberOfClips, double MinClipDurationSeconds,
    double MaxClipDurationSeconds, double PreferredClipDurationSeconds)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => NumberOfClips is >= 1 and <= 10
        && double.IsFinite(MinClipDurationSeconds) && double.IsFinite(MaxClipDurationSeconds)
        && double.IsFinite(PreferredClipDurationSeconds)
        && MinClipDurationSeconds >= 5 && MaxClipDurationSeconds <= 180
        && MinClipDurationSeconds <= PreferredClipDurationSeconds && PreferredClipDurationSeconds <= MaxClipDurationSeconds;
}

public sealed record ClipCandidate(Guid Id, double StartSeconds, double EndSeconds, string Title,
    string Description, string OpeningHook, string Reason, int EngagementScore, string SourceQuote,
    int StartSegment, int EndSegment)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
}

public sealed record ClipSelectionResult(string Model, ClipSelectionSettings Settings,
    IReadOnlyList<ClipCandidate> Candidates, IReadOnlyList<string> Warnings);
public sealed record ClipSelectionRequest(Transcript Transcript, string Model, ClipSelectionSettings Settings,
    Action<int, int> Progress);
public interface IClipSelectionService
{
    Task<ClipSelectionResult> SelectAsync(ClipSelectionRequest request, CancellationToken token);
}

public sealed record SelectionInput(string? OllamaModel, int NumberOfClips, double MinClipDurationSeconds,
    double MaxClipDurationSeconds, double PreferredClipDurationSeconds, bool RestoreCandidates = false, bool RestoreVideos = false)
{
    public ClipSelectionSettings Settings => new(NumberOfClips, MinClipDurationSeconds,
        MaxClipDurationSeconds, PreferredClipDurationSeconds);
}

public static class TranscriptValidation
{
    public static void Validate(Transcript transcript, int maxDuration)
    {
        if (!double.IsFinite(transcript.DurationSeconds) || transcript.DurationSeconds <= 0 || transcript.DurationSeconds > maxDuration
            || string.IsNullOrWhiteSpace(transcript.Language) || transcript.Language.Length > 100
            || !InputValidation.IsModelName(transcript.Model) || string.IsNullOrWhiteSpace(transcript.Timing)
            || transcript.Timing.Length > 1000 || transcript.Segments is null || transcript.Segments.Count is < 1 or > 100000
            || transcript.Warnings is null || transcript.Warnings.Count > 1000 || transcript.Warnings.Any(w => w is null || w.Length > 1000))
            throw new ProcessingException("Saved transcript has invalid metadata or exceeds supported limits.");
        double previous = -1;
        long characters = 0;
        foreach (var segment in transcript.Segments)
        {
            if (segment is null || !double.IsFinite(segment.StartSeconds) || !double.IsFinite(segment.EndSeconds)
                || segment.StartSeconds < previous || segment.StartSeconds < 0 || segment.EndSeconds < segment.StartSeconds
                || segment.EndSeconds > transcript.DurationSeconds || string.IsNullOrWhiteSpace(segment.Text) || segment.Text.Length > 10000)
                throw new ProcessingException("Saved transcript has invalid segments or timestamps.");
            previous = segment.StartSeconds;
            characters += segment.Text.Length;
            if (characters > 2_000_000) throw new ProcessingException("Transcript text exceeds the supported size limit.");
        }
    }
}