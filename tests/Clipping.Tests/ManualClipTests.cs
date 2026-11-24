using System.Globalization;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class ManualClipTests
{
    [TestCase("0:45", 45)]
    [TestCase("1:25", 85)]
    [TestCase("2: 50", 170)]
    [TestCase("1:02:30.125", 3750.125)]
    [TestCase("85.25", 85.25)]
    [TestCase(" 0:00 ", 0)]
    public void TimestampsAreInvariantAndAcceptUserExamples(string value, double expected)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("bg-BG");
            Assert.That(ManualClipPlan.ParseTime(value), Is.EqualTo(expected));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [TestCase("")]
    [TestCase("-1")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("1:60")]
    [TestCase("1:60:00")]
    [TestCase("1.5:00")]
    [TestCase("1:2:3:4")]
    [TestCase("1,25")]
    [TestCase("1e2")]
    [TestCase("1:")]
    public void InvalidTimesAreRejected(string value) =>
        Assert.That(() => ManualClipPlan.ParseTime(value), Throws.ArgumentException);

    [Test]
    public void ExplicitRangesKeepOrderOverlapsAndExactTimesWithoutInventingAiMetadata()
    {
        var plan = ManualClipPlan.Create(300, [new("0:45", "1:25"), new("2:20", "2: 50"), new("0:50", "1:00")], 14400);
        var ranges = VideoClipRange.FromManual(plan);
        Assert.That(ranges.Select(c => c.StartSeconds), Is.EqualTo(new[] { 45, 140, 50 }));
        Assert.That(ranges.Select(c => c.EndSeconds), Is.EqualTo(new[] { 85, 170, 60 }));
        Assert.That(ranges.Select(c => c.Title), Is.EqualTo(new[] { "Manual clip 1", "Manual clip 2", "Manual clip 3" }));
        Assert.That(ranges.All(c => c.EngagementScore == 0), Is.True);
        Assert.That(ranges.Select(c => c.Id).Distinct().Count(), Is.EqualTo(3));
    }

    [TestCase("20", "10")]
    [TestCase("10", "10")]
    [TestCase("0", "0.99")]
    [TestCase("0", "180.01")]
    [TestCase("99", "101")]
    public void InvalidOrOutOfSourceRangesCannotReachEncoding(string start, string end) =>
        Assert.That(() => ManualClipPlan.Create(100, [new(start, end)], 14400), Throws.TypeOf<ProcessingException>());

    [TestCase(0)]
    [TestCase(11)]
    public void ClipCountsOutsideOneToTenAreRejected(int count) =>
        Assert.That(() => ManualClipPlan.Create(300, Enumerable.Range(0, count).Select(_ => new ManualClipInput("0", "10")).ToArray(), 14400), Throws.ArgumentException);

    [Test]
    public void ManualLifecycleRetainsRangesOnFailureAndDoesNotAllowAiAnalysis()
    {
        var job = new VideoJob(Guid.NewGuid(), "Manual upload", null, "", "", isManual: true);
        job.Transition(JobStatus.Queued, 5, "Queued");
        job.Transition(JobStatus.Preparing, 10, "Preparing");
        Assert.That(job.CompleteManual(new(300, [])), Is.True);
        Assert.That(job.GetTranscript(), Is.Null);
        Assert.That(job.GetSelection(), Is.Null);
        Assert.That(job.QueueSelection("safe", TestData.Settings), Is.False);
        var plan = ManualClipPlan.Create(300, [new("0:45", "1:25")], 14400);
        Assert.That(job.QueueManualRender(plan, new(CropStrategy.Fit)), Is.True);
        Assert.That(job.BeginRender(), Is.True);
        job.RenderFailed("Tool failed");
        Assert.That(job.Snapshot().Status, Is.EqualTo(JobStatus.ReadyForVideoGeneration));
        Assert.That(job.GetManualPlan(), Is.EqualTo(plan));
        Assert.That(job.QueueManualRender(plan, new(CropStrategy.Center)), Is.True);
        Assert.That(job.BeginRender(), Is.True);
        var clip = plan.Clips[0];
        Assert.That(job.CompleteRender(new(Guid.NewGuid(), new(CropStrategy.Center),
            [new(clip.Id, "Manual clip 1", 45, 85, 40, 0, 100)])), Is.True);
        Assert.That(job.GetRender()!.Clips[0].DurationSeconds, Is.EqualTo(40));
        Assert.That(job.Cancel(), Is.True);
        Assert.That(job.GetRender(), Is.Null);
        Assert.That(job.QueueManualRender(plan, new()), Is.False);
    }

    [TestCase(CropStrategy.Center)]
    [TestCase(CropStrategy.Fit)]
    public async Task ManualEncoderUsesExactRangesAndNeverCallsWhisperOrOllama(CropStrategy strategy)
    {
        var root = Path.Combine(Path.GetTempPath(), "manual-encoder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var runner = new RenderRunner();
            var options = Options.Create(new LocalOptions());
            var service = new FFmpegVideoGenerationService(runner, new VideoService(runner, options), options);
            var plan = ManualClipPlan.Create(300, [new("0:45", "1:25"), new("2:20", "2:50")], 14400);
            var progress = new List<(int, int)>();
            var result = await service.RenderManualAsync("source.mkv", root, plan, new(strategy), (done, total) => progress.Add((done, total)), CancellationToken.None);
            Assert.That(result.Clips.Select(c => c.DurationSeconds), Is.EqualTo(new[] { 40, 30 }));
            Assert.That(runner.Calls.Select(c => c.Operation), Is.EqualTo(new[] { "Video inspection (ffprobe)", "Vertical clip rendering (FFmpeg)",
                "Rendered clip verification (ffprobe)", "Vertical clip rendering (FFmpeg)", "Rendered clip verification (ffprobe)" }));
            var encodes = runner.Calls.Where(c => c.Operation == "Vertical clip rendering (FFmpeg)").ToArray();
            Assert.That(encodes.Select(c => c.Args[Array.IndexOf(c.Args, "-ss") + 1]), Is.EqualTo(new[] { "45", "140" }));
            Assert.That(encodes.Select(c => c.Args[Array.IndexOf(c.Args, "-t") + 1]), Is.EqualTo(new[] { "40", "30" }));
            Assert.That(encodes[0].Args[Array.IndexOf(encodes[0].Args, "-vf") + 1], Is.EqualTo(VideoCommands.CropFilter(new(strategy))));
            Assert.That(progress, Is.EqualTo(new[] { (0, 2), (1, 2), (2, 2) }));
            Assert.That(Directory.GetFiles(root).All(f => Path.GetExtension(f) == ".mp4"), Is.True);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class RenderRunner : IProcessRunner
    {
        internal List<(string Operation, string[] Args)> Calls { get; } = [];
        private double duration;
        public async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation, int timeoutSeconds,
            CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576)
        {
            var args = arguments.ToArray(); Calls.Add((operation, args));
            if (operation == "Video inspection (ffprobe)")
                return """{"format":{"duration":"300"},"streams":[{"codec_type":"video","width":640,"height":360},{"codec_type":"audio"}]}""";
            if (operation == "Vertical clip rendering (FFmpeg)")
            {
                duration = double.Parse(args[Array.IndexOf(args, "-t") + 1], CultureInfo.InvariantCulture);
                await File.WriteAllBytesAsync(args[^1], [1, 2, 3], token);
                return "";
            }
            if (operation == "Rendered clip verification (ffprobe)") return TestData.OutputMetadata(duration);
            throw new InvalidOperationException("Unexpected processing: " + operation);
        }
    }
}