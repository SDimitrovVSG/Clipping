using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class WhisperRecoveryTests
{
    private string root = null!;
    private LocalOptions options = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "Clipping-Whisper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "model.bin"), "test model");
        File.WriteAllText(Path.Combine(root, "source.wav"), "test source");
        options = new() { FFmpegPath = "test-ffmpeg", WhisperPath = "test-whisper", WhisperModels = new() { ["tiny"] = "model.bin" } };
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, true);

    [Test]
    public async Task Reported602SecondChunkOverrunIsRetranscribedWithoutAcceptingOrClampingBadSpeech()
    {
        var runner = new ScriptedRunner(attempt => attempt.Number == 1
            ? Json(601800, 628580, "invalid speech")
            : Json((attempt.Duration - 0.2) * 1000, attempt.Duration * 1000, "valid speech"));
        var progress = new List<(int, int)>();
        var transcript = await Service(runner).TranscribeAsync(Request(602, (done, total) => progress.Add((done, total))), CancellationToken.None);
        var retries = runner.Attempts.Where(a => a.ResetContext).ToArray();
        Assert.That(retries, Has.Length.EqualTo(24));
        Assert.That(retries.Select(a => a.Duration), Is.All.LessThanOrEqualTo(30));
        Assert.That(retries[0].Start, Is.Zero);
        Assert.That(retries[^1].Start + retries[^1].Duration, Is.EqualTo(602));
        foreach (var retry in retries)
            Assert.That(retry.Arguments, Does.Contain("--no-timestamps"));
        for (var i = 1; i < retries.Length; i++)
            Assert.That(retries[i].Start, Is.LessThan(retries[i - 1].Start + retries[i - 1].Duration));
        Assert.That(runner.Attempts.Count(a => !a.ResetContext), Is.EqualTo(2));
        Assert.That(transcript.Segments.Select(s => s.Text), Is.All.EqualTo("valid speech"));
        Assert.That(transcript.Segments[^1].StartSeconds, Is.EqualTo(601.8).Within(1e-8));
        Assert.That(transcript.Segments[^1].EndSeconds, Is.EqualTo(602));
        Assert.That(() => TranscriptValidation.Validate(transcript, options.MaxVideoDurationSeconds), Throws.Nothing);
        Assert.That(transcript.Warnings, Has.Some.Contains("re-transcribed"));
        Assert.That(progress, Is.EqualTo(new[] { (0, 2), (1, 2), (2, 2) }));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public void RecoveryRejectsRatherThanClipsTheFormer230MillisecondBoundaryCase()
    {
        var runner = new ScriptedRunner(attempt => !attempt.ResetContext
            ? Json(601800, 628580, "invalid original")
            : JsonSerializer.Serialize(new
            {
                result = new { language = "en" }, transcription = new[]
                {
                    new { text = "real", offsets = new { from = 1000d, to = 1250d } },
                    new { text = "cutoff", offsets = new { from = (attempt.Duration - 0.48) * 1000, to = (attempt.Duration + 0.23) * 1000 } },
                    new { text = "outside", offsets = new { from = (attempt.Duration + 0.81) * 1000, to = (attempt.Duration + 8.32) * 1000 } }
                }
            }));
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(100), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("short-window retry also returned invalid timing"));
        Assert.That(runner.Attempts, Has.Count.EqualTo(2));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public void BeyondAudioTailDuringRecoveryIsRejectedRatherThanDropped()
    {
        var runner = new ScriptedRunner(attempt => attempt.Number == 1
            ? Json(601800, 628580, "invalid original")
            : !attempt.ResetContext ? Json(3000, 3250, "real")
            : JsonSerializer.Serialize(new
            {
                result = new { language = "en" }, transcription = new[]
                {
                    new { text = "real", offsets = new { from = 3000d, to = 3250d } },
                    new { text = "private outside tail", offsets = new { from = (attempt.Duration + 0.81) * 1000, to = (attempt.Duration + 8.32) * 1000 } }
                }
            }));
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(602), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("short-window retry also returned invalid timing")
                .And.Message.Not.Contains("private outside tail"));
        Assert.That(runner.Attempts, Has.Count.EqualTo(2));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public async Task RecoveryKeepsOriginalAudioOffsetsAndDoesNotRerunEarlierSuccessfulChunks()
    {
        options.TranscriptionChunkSeconds = 60;
        var runner = new ScriptedRunner(attempt => attempt.Number == 2
            ? Json(61800, 88580, "invalid speech")
            : Json(attempt.ResetContext ? 3000 : 1000, attempt.ResetContext ? 3500 : 1500, $"speech-{attempt.Start}"));
        var transcript = await Service(runner).TranscribeAsync(Request(120), CancellationToken.None);
        Assert.That(runner.Attempts.Where(a => !a.ResetContext).Select(a => a.Start), Is.EqualTo(new double[] { 0, 58 }));
        Assert.That(runner.Attempts.Where(a => a.ResetContext).Select(a => a.Start), Is.EqualTo(new double[] { 58, 82, 108 }));
        Assert.That(transcript.Segments[0], Is.EqualTo(new TranscriptSegment(1, 1.5, "speech-0")));
        Assert.That(transcript.Segments.Skip(1).Select(s => s.StartSeconds), Is.EqualTo(new double[] { 61, 85, 111 }));
        Assert.That(transcript.Language, Is.EqualTo("en"));
        Assert.That(transcript.DurationSeconds, Is.EqualTo(120));
        Assert.That(transcript.Warnings, Has.Some.Contains("chunk 2"));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public async Task ValidTimingDoesNotChangeNormalWhisperArgumentsOrRetry()
    {
        var runner = new ScriptedRunner(_ => Json(1000, 1250, "word"));
        var transcript = await Service(runner).TranscribeAsync(Request(20), CancellationToken.None);
        Assert.That(runner.Attempts, Has.Count.EqualTo(1));
        Assert.That(runner.Attempts[0].Arguments, Does.Not.Contain("--max-context"));
        Assert.That(runner.Attempts[0].Arguments, Does.Not.Contain("--no-timestamps"));
        Assert.That(transcript.Segments.Single(), Is.EqualTo(new TranscriptSegment(1, 1.25, "word")));
        Assert.That(transcript.Warnings, Is.Empty);
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public void StillInvalidShortWindowFailsAfterOneRecoveryAttempt()
    {
        var runner = new ScriptedRunner(_ => Json(1000, 1000000, "invalid"));
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(100), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("short-window retry also returned invalid timing"));
        Assert.That(runner.Attempts, Has.Count.EqualTo(2));
        Assert.That(runner.Attempts[1].ResetContext, Is.True);
        AssertTemporaryFilesRemoved();
    }

    [TestCase("not JSON")]
    [TestCase("{}")]
    public void InvalidJsonDoesNotTriggerTimestampRecovery(string json)
    {
        var runner = new ScriptedRunner(_ => json);
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(100), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("invalid JSON"));
        Assert.That(runner.Attempts, Has.Count.EqualTo(1));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public void FailedProcessDoesNotTriggerTimestampRecovery()
    {
        var runner = new ScriptedRunner(_ => throw new ProcessingException("test tool failure"));
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(100), CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.EqualTo("test tool failure"));
        Assert.That(runner.Attempts, Has.Count.EqualTo(1));
        AssertTemporaryFilesRemoved();
    }

    [Test]
    public void CancellationStopsRecoveryWithoutProcessingRemainingWindows()
    {
        using var cancellation = new CancellationTokenSource();
        var runner = new ScriptedRunner(attempt =>
        {
            if (attempt.ResetContext)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            return Json(1000, 1000000, "invalid");
        });
        Assert.That(async () => await Service(runner).TranscribeAsync(Request(100), cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(runner.Attempts, Has.Count.EqualTo(2));
        AssertTemporaryFilesRemoved();
    }

    private WhisperCppTranscriptionService Service(IProcessRunner runner) => new(runner, Options.Create(options),
        new TestEnvironment(root), NullLogger<WhisperCppTranscriptionService>.Instance);

    private TranscriptionRequest Request(double duration, Action<int, int>? progress = null) =>
        new(Path.Combine(root, "source.wav"), root, "tiny", duration, progress ?? ((_, _) => { }));

    private void AssertTemporaryFilesRemoved()
    {
        Assert.That(Directory.GetFiles(root, "chunk-*"), Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(root, "source.wav")), Is.EqualTo("test source"));
    }

    private static string Json(double from, double to, string text) => JsonSerializer.Serialize(new
    {
        result = new { language = "en" },
        transcription = new[] { new { text, offsets = new { from, to } } }
    });

    private sealed record Attempt(int Number, double Start, double Duration, bool ResetContext, IReadOnlyList<string> Arguments);

    private sealed class ScriptedRunner(Func<Attempt, string> respond) : IProcessRunner
    {
        public List<Attempt> Attempts { get; } = [];
        private double start;
        private double duration;

        public async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation,
            int timeoutSeconds, CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576)
        {
            token.ThrowIfCancellationRequested();
            var args = arguments.ToArray();
            if (executable == "test-ffmpeg")
            {
                start = double.Parse(args[Array.IndexOf(args, "-ss") + 1], CultureInfo.InvariantCulture);
                duration = double.Parse(args[Array.IndexOf(args, "-t") + 1], CultureInfo.InvariantCulture);
                await File.WriteAllTextAsync(args[^1], "test audio chunk", token);
            }
            else
            {
                var contextIndex = Array.IndexOf(args, "--max-context");
                var attempt = new Attempt(Attempts.Count + 1, start, duration,
                    contextIndex >= 0 && args[contextIndex + 1] == "0", args);
                Attempts.Add(attempt);
                await File.WriteAllTextAsync(args[Array.IndexOf(args, "--output-file") + 1] + ".json", respond(attempt), token);
            }
            return "";
        }
    }
}