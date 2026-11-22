using System.Text.Json;

namespace Clipping;

public sealed record TranscriptChunk(string Language, IReadOnlyList<TranscriptSegment> Segments);
public sealed record AudioChunk(int Index, double CoreStart, double CoreEnd, double AudioStart, double AudioEnd);

public static class WhisperTranscriptParser
{
    public static AudioChunk[] Chunks(double duration, int seconds, int overlap)
    {
        if (!double.IsFinite(duration) || duration <= 0 || seconds < 1 || overlap < 0 || overlap * 2 >= seconds)
            throw new ArgumentException("Invalid transcription chunk settings.");
        var count = checked((int)Math.Ceiling(duration / seconds));
        return Enumerable.Range(0, count).Select(i => new AudioChunk(i, i * (double)seconds,
            Math.Min(duration, (i + 1) * (double)seconds), Math.Max(0, i * (double)seconds - overlap),
            Math.Min(duration, (i + 1) * (double)seconds + overlap))).ToArray();
    }

    public static TranscriptChunk Parse(string json, AudioChunk chunk)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var language = root.GetProperty("result").GetProperty("language").GetString();
            if (string.IsNullOrWhiteSpace(language) || language.Length > 20)
                throw new ProcessingException("Whisper did not return a valid detected language.");
            var items = root.GetProperty("transcription");
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 100000)
                throw new ProcessingException("Whisper returned an invalid transcription list.");
            var segments = new List<TranscriptSegment>();
            double previous = -1;
            foreach (var item in items.EnumerateArray())
            {
                var text = item.GetProperty("text").GetString()?.Trim();
                if (string.IsNullOrEmpty(text)) continue;
                if (text.Length > 10000) throw new ProcessingException("Whisper returned an oversized transcript segment.");
                var offsets = item.GetProperty("offsets");
                var from = offsets.GetProperty("from").GetDouble() / 1000;
                var to = offsets.GetProperty("to").GetDouble() / 1000;
                if (!double.IsFinite(from) || !double.IsFinite(to) || from < 0 || to < from)
                    throw new ProcessingException("Whisper returned invalid segment timestamps.");
                if (item.TryGetProperty("tokens", out var tokens))
                {
                    var spoken = tokens.EnumerateArray().Where(t => t.TryGetProperty("text", out var tokenText)
                        && tokenText.GetString() is { } value && !value.StartsWith("[_", StringComparison.Ordinal)
                        && value.Any(char.IsLetterOrDigit) && t.TryGetProperty("offsets", out _)).ToArray();
                    if (spoken.Length > 0)
                    {
                        // Punctuation/timestamp tokens can extend beyond the final audio sample.
                        var starts = spoken.Select(t => t.GetProperty("offsets").GetProperty("from").GetDouble() / 1000).ToArray();
                        var ends = spoken.Select(t => t.GetProperty("offsets").GetProperty("to").GetDouble() / 1000).ToArray();
                        if (starts.Zip(ends).Any(t => !double.IsFinite(t.First) || !double.IsFinite(t.Second)
                            || t.First < from || t.Second < t.First || t.Second > to))
                            throw new ProcessingException("Whisper returned invalid word-token timestamps.");
                        from = starts.Min();
                        to = ends.Max();
                    }
                }
                if (!double.IsFinite(from) || !double.IsFinite(to) || from < 0 || to < from || from < previous
                    || to > chunk.AudioEnd - chunk.AudioStart + 0.1)
                    throw new ProcessingException("Whisper returned invalid or unordered timestamps.");
                previous = from;
                // Whisper can round to the next 10 ms at the end of an audio chunk.
                var start = Math.Min(chunk.AudioEnd, chunk.AudioStart + from);
                var end = Math.Min(chunk.AudioEnd, chunk.AudioStart + to);
                segments.Add(new(start, end, text));
            }
            return new(language, segments);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ProcessingException("Whisper returned invalid JSON. Use a whisper-cli version supporting --output-json-full.", ex);
        }
    }

    public static string? Stitch(List<TranscriptSegment> accumulated, TranscriptChunk next, AudioChunk chunk)
    {
        if (chunk.Index == 0) { accumulated.AddRange(next.Segments); return null; }
        static string Key(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var incoming = next.Segments;
        var bestLength = 0;
        var bestOld = -1;
        var bestNew = -1;
        var bestDistance = double.MaxValue;
        var bestCleanSeam = false;
        for (var i = accumulated.Count - 1; i >= 0 && accumulated[i].EndSeconds >= chunk.AudioStart; i--)
        {
            for (var j = 0; j < incoming.Count && incoming[j].StartSeconds <= chunk.CoreStart + (chunk.CoreStart - chunk.AudioStart); j++)
            {
                var key = Key(accumulated[i].Text);
                if (key.Length == 0 || key != Key(incoming[j].Text)
                    || Math.Abs(accumulated[i].StartSeconds - incoming[j].StartSeconds) > 2) continue;
                var length = 0;
                while (i + length < accumulated.Count && j + length < incoming.Count
                    && Key(accumulated[i + length].Text) == Key(incoming[j + length].Text)) length++;
                for (var offset = 0; offset < length; offset++)
                {
                    var distance = Math.Abs(incoming[j + offset].StartSeconds - chunk.CoreStart);
                    var cleanSeam = i + offset == 0 || accumulated[i + offset - 1].EndSeconds <= incoming[j + offset].StartSeconds;
                    if (length > bestLength || length == bestLength
                        && (cleanSeam && !bestCleanSeam || cleanSeam == bestCleanSeam && distance < bestDistance))
                    {
                        bestLength = length;
                        bestDistance = distance;
                        bestCleanSeam = cleanSeam;
                        bestOld = i + offset;
                        bestNew = j + offset;
                    }
                }
            }
        }
        if (bestLength >= 2)
        {
            accumulated.RemoveRange(bestOld, accumulated.Count - bestOld);
            accumulated.AddRange(incoming.Skip(bestNew));
            return bestCleanSeam ? null : $"Speech timing overlaps at the {chunk.CoreStart:0.##}-second chunk boundary. Review synchronization.";
        }
        // Silence/no shared phrase: use timestamp ownership, but disclose uncertain speech boundaries.
        var uncertain = accumulated.Any(s => s.EndSeconds > chunk.AudioStart && s.StartSeconds >= chunk.AudioStart)
            && incoming.Any(s => s.StartSeconds < chunk.CoreStart && s.EndSeconds > chunk.AudioStart);
        accumulated.RemoveAll(s => (s.StartSeconds + s.EndSeconds) / 2 >= chunk.CoreStart);
        accumulated.AddRange(incoming.Where(s => (s.StartSeconds + s.EndSeconds) / 2 >= chunk.CoreStart));
        return uncertain ? $"Speech near {chunk.CoreStart:0.##} seconds could not be confidently aligned. Review this chunk boundary." : null;
    }
}