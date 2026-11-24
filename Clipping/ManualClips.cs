using System.Globalization;

namespace Clipping;

public sealed record ManualClip(Guid Id, double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
}

public sealed record ManualClipInput(string Start, string End);
public sealed record ManualRenderInput(IReadOnlyList<ManualClipInput> Clips, VideoRenderSettings Settings);
public sealed record ManualClipPlan(double DurationSeconds, IReadOnlyList<ManualClip> Clips)
{
    public void Validate(int maxDuration)
    {
        if (!double.IsFinite(DurationSeconds) || DurationSeconds <= 0 || DurationSeconds > maxDuration
            || Clips is null || Clips.Count > 10 || Clips.Any(c => c is null || c.Id == Guid.Empty
                || !double.IsFinite(c.StartSeconds) || !double.IsFinite(c.EndSeconds)
                || c.StartSeconds < 0 || c.EndSeconds > DurationSeconds || c.DurationSeconds is < 1 or > 180)
            || Clips.Select(c => c.Id).Distinct().Count() != Clips.Count)
            throw new ProcessingException("Choose 1-10 clips, each 1-180 seconds long, with start < end and both times inside the video.");
    }

    public static double ParseTime(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32)
            throw new ArgumentException("Enter a time as seconds, M:SS or H:MM:SS (decimals allowed).");
        var parts = text.Trim().Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 3) throw new ArgumentException("Use seconds, M:SS or H:MM:SS.");
        double total = 0;
        for (var index = 0; index < parts.Length; index++)
        {
            var last = index == parts.Length - 1;
            if (!double.TryParse(parts[index], last ? NumberStyles.AllowDecimalPoint : NumberStyles.None,
                    CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0
                || index > 0 && value >= 60)
                throw new ArgumentException("Invalid timestamp. Minutes/seconds after a colon must be below 60; use a dot for decimals.");
            total = total * 60 + value;
        }
        if (!double.IsFinite(total)) throw new ArgumentException("Timestamp is too large.");
        return total;
    }

    public static ManualClipPlan Create(double duration, IReadOnlyList<ManualClipInput> clips, int maxDuration)
    {
        if (clips is null || clips.Count is < 1 or > 10 || clips.Any(c => c is null))
            throw new ArgumentException("Choose between 1 and 10 clips.");
        var plan = new ManualClipPlan(duration, clips.Select(c => new ManualClip(Guid.NewGuid(), ParseTime(c.Start), ParseTime(c.End))).ToArray());
        plan.Validate(maxDuration);
        return plan;
    }
}

public sealed record VideoClipRange(Guid Id, double StartSeconds, double EndSeconds, string Title, int EngagementScore = 0)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
    public static VideoClipRange FromCandidate(ClipCandidate clip) => new(clip.Id, clip.StartSeconds, clip.EndSeconds, clip.Title, clip.EngagementScore);
    public static VideoClipRange[] FromManual(ManualClipPlan plan) => plan.Clips
        .Select((clip, index) => new VideoClipRange(clip.Id, clip.StartSeconds, clip.EndSeconds, $"Manual clip {index + 1}")).ToArray();
}