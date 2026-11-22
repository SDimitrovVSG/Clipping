namespace Clipping;

public sealed record TranscriptSegment(double StartSeconds, double EndSeconds, string Text);
public sealed record Transcript(double DurationSeconds, string Language, string Model,
    string Timing, IReadOnlyList<TranscriptSegment> Segments, IReadOnlyList<string> Warnings);
public sealed record TranscriptionRequest(string AudioPath, string WorkDirectory, string Model,
    double DurationSeconds, Action<int, int> Progress);

public interface ITranscriptionService
{
    Task<Transcript> TranscribeAsync(TranscriptionRequest request, CancellationToken token);
}

public sealed class ProcessingException(string message, Exception? inner = null) : Exception(message, inner);