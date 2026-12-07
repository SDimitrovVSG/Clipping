using System.Text.Json;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class WhisperTimestampTests
{
    [TestCase(-100, 500, "invalid segment interval")]
    [TestCase(500, 100, "invalid segment interval")]
    [TestCase(1000, 10110, "end exceeds audio duration")]
    public void InvalidSegmentErrorsIdentifyChunkIntervalAndReasonWithoutSpeech(int from, int to, string reason)
    {
        var json = JsonSerializer.Serialize(new { result = new { language = "en" },
            transcription = new[] { new { text = "private speech", offsets = new { from, to } } } });
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(2, 20, 30, 20, 30)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("chunk 3, segment 1")
                .And.Message.Contains(reason).And.Message.Contains("chunk duration 10s")
                .And.Message.Not.Contains("private speech"));
    }

    [Test]
    public void BackwardSpeechIsRejectedWithoutSortingOrChangingItsTimes()
    {
        var json = JsonSerializer.Serialize(new { result = new { language = "en" }, transcription = new[]
        {
            new { text = "First", offsets = new { from = 1000, to = 2000 } },
            new { text = "Second", offsets = new { from = 500, to = 900 } }
        } });
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(0, 0, 10, 0, 10)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("segment 2")
                .And.Message.Contains("start precedes previous start 1s").And.Message.Contains("interval 0.5-0.9s"));
    }

    [TestCase(-10, 500)]
    [TestCase(1000, 500)]
    [TestCase(500, 2010)]
    public void BadWordTokenIntervalsIdentifyTheirEnclosingSegment(int from, int to)
    {
        var json = JsonSerializer.Serialize(new { result = new { language = "en" }, transcription = new[]
        {
            new { text = "private speech", offsets = new { from = 0, to = 2000 }, tokens = new[]
                { new { text = "private", offsets = new { from, to } } } }
        } });
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(0, 0, 10, 0, 10)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("invalid word-token interval within segment 0-2s")
                .And.Message.Not.Contains("private"));
    }

    [Test]
    public void PunctuationPastAudioEndDoesNotInvalidatePreciselyTimedSpeech()
    {
        const string json = """
            {"result":{"language":"en"},"transcription":[{"text":"Word!","offsets":{"from":9000,"to":11000},"tokens":[
            {"text":"Word","offsets":{"from":9500,"to":9990}},
            {"text":"!","offsets":{"from":9990,"to":11000}}]}]}
            """;
        var result = WhisperTranscriptParser.Parse(json, new(1, 10, 20, 10, 20));
        var segment = result.Segments.Single();
        Assert.That(segment.StartSeconds, Is.EqualTo(19.5).Within(1e-10));
        Assert.That(segment.EndSeconds, Is.EqualTo(19.99).Within(1e-10));
        Assert.That(segment.Text, Is.EqualTo("Word!"));
    }

    [Test]
    public void ExistingEndRoundingAllowanceRemainsBoundedToChunkEnd()
    {
        const string json = """
            {"result":{"language":"en"},"transcription":[{"text":"Word","offsets":{"from":9990,"to":10010}}]}
            """;
        var result = WhisperTranscriptParser.Parse(json, new(0, 0, 10, 0, 10));
        Assert.That(result.Segments.Single(), Is.EqualTo(new TranscriptSegment(9.99, 10, "Word")));
    }
}