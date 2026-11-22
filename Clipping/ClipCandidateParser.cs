using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace Clipping;

public static partial class ClipCandidateParser
{
    public static IReadOnlyList<ClipCandidate> ParseSelection(string json, Transcript transcript,
        ClipSelectionSettings settings, int firstSegment, int lastSegment)
    {
        try
        {
            var ranges = ClipRanges.Create(transcript, settings, firstSegment, lastSegment);
            using var document = JsonDocument.Parse(json);
            ClipResponseSchema.Validate(document.RootElement, ClipResponseSchema.Create(ranges.Count, settings.NumberOfClips, includeQuotes: false));
            var proposals = document.RootElement.GetProperty("clips").EnumerateArray().Select(item =>
            {
                var rangeId = checked((int)item.GetProperty("rangeId").GetDouble());
                if (rangeId >= ranges.Count) throw new ClipResponseException("Selected range is not available.");
                var opening = ClipRanges.OpeningText(transcript, ranges[rangeId]);
                var quote = string.Concat(opening.EnumerateRunes().Take(300).Select(rune => rune.ToString())).Trim();
                return new
                {
                    rangeId,
                    title = item.GetProperty("title").GetString(),
                    description = item.GetProperty("description").GetString(),
                    reason = item.GetProperty("reason").GetString(),
                    engagementScore = item.GetProperty("engagementScore").GetDouble(),
                    openingHook = quote,
                    sourceQuote = quote
                };
            }).ToArray();
            return Parse(JsonSerializer.Serialize(new { clips = proposals }), transcript, settings, firstSegment, lastSegment);
        }
        catch (JsonException ex) { throw new ClipResponseException("Clip response is not valid JSON: " + ex.Message.Split('\n')[0]); }
    }

    public static void ValidateSaved(ClipSelectionResult result, Transcript transcript)
    {
        if (result.Settings is null || !result.Settings.IsValid || !InputValidation.IsModelName(result.Model)
            || result.Candidates is null || result.Candidates.Count < 1 || result.Candidates.Count > result.Settings.NumberOfClips
            || result.Warnings is null || result.Warnings.Count > 1000 || result.Warnings.Any(w => w is null || w.Length > 1000)
            || result.Candidates.Any(c => c is null || c.Id == Guid.Empty)
            || result.Candidates.Select(c => c.Id).Distinct().Count() != result.Candidates.Count)
            throw new ProcessingException("Saved suggestions have invalid metadata.");
        double previousEnd = -1;
        foreach (var clip in result.Candidates)
        {
            if (clip.StartSegment < 0 || clip.EndSegment < clip.StartSegment || clip.EndSegment >= transcript.Segments.Count)
                throw new ProcessingException("Saved suggestions have invalid segment indices.");
            var ranges = ClipRanges.Create(transcript, result.Settings, clip.StartSegment, clip.EndSegment);
            var range = ranges.FirstOrDefault(r => r.StartSegment == clip.StartSegment && r.EndSegment == clip.EndSegment);
            if (range is null || clip.StartSeconds != range.StartSeconds || clip.EndSeconds != range.EndSeconds || clip.StartSeconds < previousEnd)
                throw new ProcessingException("Saved suggestions do not match source timestamps, sentence ranges, or non-overlap requirements.");
            previousEnd = clip.EndSeconds;
            var proposal = new { rangeId = range.RangeId, title = clip.Title, description = clip.Description, openingHook = clip.OpeningHook,
                reason = clip.Reason, sourceQuote = clip.SourceQuote, engagementScore = clip.EngagementScore };
            try { Parse(JsonSerializer.Serialize(new { clips = new[] { proposal } }), transcript, result.Settings, clip.StartSegment, clip.EndSegment); }
            catch (ClipResponseException ex) { throw new ProcessingException("Saved suggestions failed source/schema validation: " + ex.Message, ex); }
        }
    }
    public static IReadOnlyList<ClipCandidate> Parse(string json, Transcript transcript,
        ClipSelectionSettings settings, int firstSegment, int lastSegment)
    {
        try
        {
            var ranges = ClipRanges.Create(transcript, settings, firstSegment, lastSegment);
            using var document = JsonDocument.Parse(json);
            ClipResponseSchema.Validate(document.RootElement,
                ClipResponseSchema.Create(ranges.Count, settings.NumberOfClips));
            var candidates = new List<ClipCandidate>();
            foreach (var item in document.RootElement.GetProperty("clips").EnumerateArray())
            {
                var rangeId = checked((int)item.GetProperty("rangeId").GetDouble());
                if (rangeId >= ranges.Count) throw new ClipResponseException("Selected range is not available.");
                var range = ranges[rangeId];
                var startIndex = range.StartSegment;
                var endIndex = range.EndSegment;
                var start = range.StartSeconds;
                var end = range.EndSeconds;
                var duration = end - start;
                if (duration < settings.MinClipDurationSeconds || duration > settings.MaxClipDurationSeconds || end <= start)
                    throw new ClipResponseException("Clip duration is outside the requested minimum/maximum.");
                string Text(string property) => item.GetProperty(property).GetString()!.Trim();
                var hook = Text("openingHook");
                var quote = Text("sourceQuote");
                var selected = transcript.Segments.Skip(startIndex).Take(endIndex - startIndex + 1).ToArray();
                var spoken = Normalize(string.Join(' ', selected.Select(s => s.Text)));
                var opening = Normalize(ClipRanges.OpeningText(transcript, range));
                if (!spoken.Contains(Normalize(quote), StringComparison.Ordinal)
                    || !opening.Contains(Normalize(hook), StringComparison.Ordinal))
                    throw new ClipResponseException("Source quote must be verbatim clip speech; opening hook must be verbatim speech from its first ten seconds.");
                candidates.Add(new(Guid.NewGuid(), start, end, Text("title"), Text("description"), hook,
                    Text("reason"), checked((int)item.GetProperty("engagementScore").GetDouble()), quote, startIndex, endIndex));
            }
            return candidates;
        }
        catch (JsonException ex) { throw new ClipResponseException("Clip response is not valid JSON: " + ex.Message.Split('\n')[0]); }
    }

    private static string Normalize(string text) => Whitespace().Replace(text.Trim(), " ").ToLowerInvariant();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}