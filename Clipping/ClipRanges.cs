using System.Text.RegularExpressions;

namespace Clipping;

public sealed record ClipRange(int RangeId, int StartSegment, int EndSegment, double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
}

public static partial class ClipRanges
{
    public static string OpeningText(Transcript transcript, ClipRange range) => string.Join(' ', transcript.Segments
        .Skip(range.StartSegment).Take(range.EndSegment - range.StartSegment + 1)
        .Where(s => s.StartSeconds < range.StartSeconds + Math.Min(10, range.DurationSeconds)).Select(s => s.Text));

    public static IReadOnlyList<ClipRange> Create(Transcript transcript, ClipSelectionSettings settings, int firstSegment, int lastSegment)
    {
        var ranges = new List<ClipRange>();
        for (var start = firstSegment; start <= lastSegment; start++)
        {
            if (start != 0 && !SentenceEnd().IsMatch(transcript.Segments[start - 1].Text.Trim())) continue;
            var choices = new List<ClipRange>();
            for (var end = start; end <= lastSegment; end++)
            {
                var duration = transcript.Segments[end].EndSeconds - transcript.Segments[start].StartSeconds;
                if (duration > settings.MaxClipDurationSeconds) break;
                if (duration < settings.MinClipDurationSeconds || duration <= 0
                    || !SentenceEnd().IsMatch(transcript.Segments[end].Text.Trim())) continue;
                choices.Add(new(0, start, end, transcript.Segments[start].StartSeconds, transcript.Segments[end].EndSeconds));
            }
            // Offer bounded alternatives at each sentence opening, not thousands of pair permutations.
            foreach (var range in choices.OrderBy(r => Math.Abs(r.DurationSeconds - settings.PreferredClipDurationSeconds))
                .ThenBy(r => r.DurationSeconds).Take(3))
                ranges.Add(range with { RangeId = ranges.Count });
        }
        return ranges;
    }

    [GeneratedRegex("[.!?。！？][\"'”’)]*$")]
    private static partial Regex SentenceEnd();
}