using System.Text.Json;

namespace Clipping;

public sealed record SelectionWindow(int FirstSegment, int LastSegment, JsonElement Segments);

public static class SelectionWindows
{
    public static IReadOnlyList<SelectionWindow> Create(Transcript transcript, int maxCharacters, double overlapSeconds,
        Func<SelectionWindow, int>? measurePrompt = null)
    {
        var encoded = transcript.Segments.Select((segment, index) => JsonSerializer.SerializeToElement(new object[]
        { index, segment.StartSeconds, segment.EndSeconds, segment.Text })).ToArray();
        var windows = new List<SelectionWindow>();
        var start = 0;
        while (start < encoded.Length)
        {
            var end = start;
            var characters = 2;
            while (end < encoded.Length && characters + encoded[end].GetRawText().Length + 1 <= maxCharacters)
                characters += encoded[end++].GetRawText().Length + 1;
            if (end == start) throw new ProcessingException("A transcript segment exceeds the analysis window limit. Increase SelectionWindowCharacters.");
            var window = new SelectionWindow(start, end - 1, JsonSerializer.SerializeToElement(encoded[start..end]));
            if (measurePrompt is not null)
            {
                int promptCharacters;
                while ((promptCharacters = measurePrompt(window)) > maxCharacters)
                {
                    if (end - start == 1)
                        throw new ProcessingException("A transcript segment and its analysis instructions exceed the full prompt limit. Increase SelectionWindowCharacters or use a larger model context.");
                    var count = Math.Clamp((int)((end - start) * (double)maxCharacters / promptCharacters * 0.9), 1, end - start - 1);
                    end = start + count;
                    window = new(start, end - 1, JsonSerializer.SerializeToElement(encoded[start..end]));
                }
            }
            windows.Add(window);
            if (windows.Count > 256) throw new ProcessingException("Transcript needs too many analysis windows. Use a shorter source or increase SelectionWindowCharacters.");
            if (end == encoded.Length) break;
            var next = end;
            var boundary = transcript.Segments[end - 1].EndSeconds - overlapSeconds;
            while (next > start && transcript.Segments[next - 1].StartSeconds >= boundary) next--;
            if (next <= start) throw new ProcessingException("Analysis window is too small for the requested clip duration. Increase SelectionWindowCharacters or lower maximum duration.");
            start = next;
        }
        return windows;
    }
}