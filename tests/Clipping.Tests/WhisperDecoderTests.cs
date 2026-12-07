using System.Text.Json;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class WhisperDecoderTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void OnlyRecoveryDisablesSegmentTimestampDecodingWhileRetainingWordTiming(bool recovering)
    {
        var args = WhisperCppTranscriptionService.Arguments("model.bin", "audio.wav", "output", new(), "auto", recovering);
        Assert.That(args.Contains("--no-timestamps"), Is.EqualTo(recovering));
        Assert.That(args.Contains("--max-context"), Is.EqualTo(recovering));
        if (recovering) Assert.That(args[Array.IndexOf(args, "--max-context") + 1], Is.EqualTo("0"));
        Assert.That(args, Does.Contain("--output-json-full").And.Contain("--split-on-word"));
        Assert.That(args[Array.IndexOf(args, "--max-len") + 1], Is.EqualTo("1"));
    }

    [Test]
    public void ReproducedResidualPassErrorIsRejectedInsteadOfDroppingItsLastRealWords()
    {
        const string json = """
            {"result":{"language":"en"},"transcription":[
            {"text":"word1","offsets":{"from":27730,"to":28330},"tokens":[{"text":"word1","offsets":{"from":27730,"to":28090}}]},
            {"text":"word2","offsets":{"from":28330,"to":28360},"tokens":[{"text":"word2","offsets":{"from":28330,"to":28360}}]},
            {"text":"","offsets":{"from":28360,"to":28360}},
            {"text":"word3","offsets":{"from":28360,"to":32860},"tokens":[{"text":"word3","offsets":{"from":28360,"to":32860}}]},
            {"text":"word4","offsets":{"from":32860,"to":38850}},
            {"text":"word5","offsets":{"from":38850,"to":44880}}]}
            """;
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(5, 130, 156, 128, 158)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("interval 28.36-32.86s"));
    }

    [Test]
    public void AudioDerivedWordTimingRetainsEveryWordInTheReproducedWindowWithoutClipping()
    {
        const string json = """
            {"result":{"language":"en"},"transcription":[
            {"text":"word1","offsets":{"from":27410,"to":27660},"tokens":[{"text":"word1","offsets":{"from":27410,"to":27660}}]},
            {"text":"word2","offsets":{"from":27660,"to":27920},"tokens":[{"text":"word2","offsets":{"from":27660,"to":27810}}]},
            {"text":"word3","offsets":{"from":27920,"to":28210},"tokens":[{"text":"word3","offsets":{"from":27920,"to":28050}}]},
            {"text":"word4","offsets":{"from":28210,"to":28370},"tokens":[{"text":"word4","offsets":{"from":28210,"to":28370}}]},
            {"text":"word5","offsets":{"from":28370,"to":28630},"tokens":[{"text":"word5","offsets":{"from":28370,"to":28630}}]},
            {"text":"word6","offsets":{"from":28630,"to":28830},"tokens":[{"text":"word6","offsets":{"from":28630,"to":28790}}]},
            {"text":"word7","offsets":{"from":28830,"to":29120},"tokens":[{"text":"part1","offsets":{"from":28830,"to":28950}},{"text":"part2","offsets":{"from":28950,"to":29050}}]},
            {"text":"word8","offsets":{"from":29120,"to":30000},"tokens":[{"text":"part1","offsets":{"from":29120,"to":29330}},{"text":"part2","offsets":{"from":29450,"to":29980}},{"text":"[_END_]","offsets":{"from":30000,"to":30000}}]}]}
            """;
        var result = WhisperTranscriptParser.Parse(json, new(5, 130, 156, 128, 158));
        Assert.That(result.Segments.Select(s => s.Text), Is.EqualTo(Enumerable.Range(1, 8).Select(i => $"word{i}")));
        var expectedStarts = new[] { 27.41, 27.66, 27.92, 28.21, 28.37, 28.63, 28.83, 29.12 };
        var expectedEnds = new[] { 27.66, 27.81, 28.05, 28.37, 28.63, 28.79, 29.05, 29.98 };
        for (var i = 0; i < expectedStarts.Length; i++)
        {
            Assert.That(result.Segments[i].StartSeconds, Is.EqualTo(128 + expectedStarts[i]).Within(1e-10));
            Assert.That(result.Segments[i].EndSeconds, Is.EqualTo(128 + expectedEnds[i]).Within(1e-10));
        }
    }

    [TestCase(101)]
    [TestCase(220)]
    [TestCase(230)]
    [TestCase(250)]
    [TestCase(2860)]
    public void DecoderRecoveryDoesNotDependOnRelaxedEndTolerances(int overrunMilliseconds)
    {
        var json = JsonSerializer.Serialize(new { result = new { language = "en" }, transcription = new[]
        {
            new { text = "word", offsets = new { from = 29520, to = 30000 + overrunMilliseconds } }
        } });
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(0, 0, 30, 0, 30)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("end exceeds audio duration"));
    }

    [Test]
    public void WhollyOutsideSuffixCannotSilentlyRemoveRealSpeechWithBadTimestamps()
    {
        const string json = """
            {"result":{"language":"en"},"transcription":[
            {"text":"first","offsets":{"from":1000,"to":1250}},
            {"text":"last","offsets":{"from":30810,"to":38320}}]}
            """;
        Assert.That(() => WhisperTranscriptParser.Parse(json, new(0, 0, 30, 0, 30)),
            Throws.TypeOf<WhisperTimestampException>().With.Message.Contains("segment 2"));
    }
}