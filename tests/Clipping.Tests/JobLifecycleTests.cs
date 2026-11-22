using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class JobLifecycleTests
{
    [Test]
    public void UploadCannotSkipProcessingStates()
    {
        var job = new VideoJob(Guid.NewGuid(), "uploaded", null, "safe", "tiny");
        Assert.That(job.Transition(JobStatus.Transcribing, 25, "skip"), Is.False);
        Assert.That(job.Complete(TestData.Transcript), Is.False);
        foreach (var state in new[] { JobStatus.Queued, JobStatus.Preparing, JobStatus.ExtractingAudio, JobStatus.Transcribing })
            Assert.That(job.Transition(state, 25, "processing"), Is.True);
        var transcript = TestData.Transcript;
        Assert.That(job.Complete(transcript), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.Snapshot().Status, Is.EqualTo(JobStatus.ReadyForClipSelection));
            Assert.That(job.Snapshot().Progress, Is.EqualTo(55));
            Assert.That(job.GetTranscript(), Is.SameAs(transcript));
        }
    }

    [TestCase(false, JobStatus.ReadyForCaptions, 90)]
    [TestCase(true, JobStatus.ReadyForExport, 95)]
    public void RenderCompletesAtTheActualCaptionStage(bool captions, JobStatus state, int progress)
    {
        var job = TestData.ReadyJob();
        var settings = new VideoRenderSettings(Captions: new(captions));
        Assert.That(job.QueueRender(settings), Is.True);
        Assert.That(job.QueueRender(settings), Is.False);
        Assert.That(job.BeginRender(), Is.True);
        var clip = job.GetSelection()!.Candidates.Single();
        var result = new VideoRenderResult(Guid.NewGuid(), settings, [new(clip.Id, clip.Title, 0, 20, 20, 8, 64)]);
        Assert.That(job.CompleteRender(result), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.Snapshot().Status, Is.EqualTo(state));
            Assert.That(job.Snapshot().Progress, Is.EqualTo(progress));
            Assert.That(job.GetRender(), Is.SameAs(result));
            Assert.That(job.QueueRender(new()), Is.True);
            Assert.That(job.GetRender(), Is.Null);
        }
    }

    [Test]
    public void RenderingFailureRetainsSuggestionsAndAllowsRetry()
    {
        var job = TestData.ReadyJob();
        var suggestions = job.GetSelection();
        Assert.That(job.QueueRender(new()) && job.BeginRender(), Is.True);
        Assert.That(job.RenderFailed("FFmpeg unavailable"), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.GetSelection(), Is.SameAs(suggestions));
            Assert.That(job.Snapshot().Error, Is.EqualTo("FFmpeg unavailable"));
            Assert.That(job.Snapshot().Progress, Is.EqualTo(70));
            Assert.That(job.QueueRender(new()), Is.True);
            Assert.That(job.Snapshot().Error, Is.Null);
        }
    }

    [Test]
    public void AnalysisFailureRetainsTranscriptAndClearsOldOutputs()
    {
        var job = TestData.ReadyJob();
        var transcript = job.GetTranscript();
        Assert.That(job.QueueSelection("safe", TestData.Settings) && job.BeginSelection(), Is.True);
        Assert.That(job.SelectionFailed("Invalid response"), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.GetTranscript(), Is.SameAs(transcript));
            Assert.That(job.GetSelection(), Is.Null);
            Assert.That(job.Snapshot().Status, Is.EqualTo(JobStatus.ReadyForClipSelection));
            Assert.That(job.Snapshot().Error, Is.EqualTo("Invalid response"));
        }
    }

    [Test]
    public void CancellationWinsOverLateResultsAndProgress()
    {
        var job = TestData.ReadyJob();
        Assert.That(job.QueueRender(new()) && job.BeginRender(), Is.True);
        Assert.That(job.Cancel(), Is.True);
        var cancelled = job.Snapshot();
        job.ReportRender(1, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.Cancellation.IsCancellationRequested, Is.True);
            Assert.That(job.CompleteRender(new(Guid.NewGuid(), new(), [])), Is.False);
            Assert.That(job.GetRender(), Is.Null);
            Assert.That(job.GetSelection(), Is.Null);
            Assert.That(job.GetTranscript(), Is.Null);
            Assert.That(job.Snapshot(), Is.EqualTo(cancelled));
            Assert.That(job.Cancel(), Is.False);
        }
    }

    [Test]
    public void CleanupClaimExcludesRenderingAndAnalysisWithoutUsingTheClock()
    {
        var job = TestData.ReadyJob();
        Assert.That(job.TryBeginCleanup(DateTimeOffset.MinValue), Is.False);
        Assert.That(job.TryBeginCleanup(DateTimeOffset.MaxValue), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.TryBeginCleanup(DateTimeOffset.MaxValue), Is.False);
            Assert.That(job.QueueRender(new()), Is.False);
            Assert.That(job.QueueSelection("safe", TestData.Settings), Is.False);
        }
    }

    [Test]
    public void JobAndQueueCapacityAreBounded()
    {
        var store = new JobStore(Options.Create(new LocalOptions { MaxJobs = 17 }));
        for (var i = 0; i < 17; i++)
        {
            var job = store.Create("uploaded", null, "safe", "tiny");
            Assert.That(job, Is.Not.Null);
            Assert.That(store.Enqueue(job), Is.EqualTo(i < 16));
        }
        Assert.That(store.Create("overflow", null, "safe", "tiny"), Is.Null);
        Assert.That(store.List(), Has.Length.EqualTo(17));
    }
}