namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class SelectionWindowTests
{
    [Test]
    public void DenseWordTranscriptFitsDefaultWindowWithoutDroppingMetadata()
    {
        var transcript = Words(429);
        var windows = SelectionWindows.Create(transcript, 16000, 65);
        Assert.That(windows, Has.Count.EqualTo(1));
        Assert.That(windows[0].FirstSegment, Is.Zero);
        Assert.That(windows[0].LastSegment, Is.EqualTo(428));
        Assert.That(windows[0].Segments.GetRawText().Length, Is.LessThanOrEqualTo(16000));
        for (var index = 0; index < transcript.Segments.Count; index++)
        {
            var row = windows[0].Segments[index];
            Assert.That(row.GetArrayLength(), Is.EqualTo(4));
            Assert.That(row[0].GetInt32(), Is.EqualTo(index));
            Assert.That(row[1].GetDouble(), Is.EqualTo(transcript.Segments[index].StartSeconds));
            Assert.That(row[2].GetDouble(), Is.EqualTo(transcript.Segments[index].EndSeconds));
            Assert.That(row[3].GetString(), Is.EqualTo(transcript.Segments[index].Text));
        }
    }

    [Test]
    public void MultipleCompactWindowsCoverAllWordsWithRequiredTemporalOverlap()
    {
        var transcript = Words(2000);
        var windows = SelectionWindows.Create(transcript, 16000, 65);
        Assert.That(windows.Count, Is.GreaterThan(1));
        Assert.That(windows.SelectMany(w => Enumerable.Range(w.FirstSegment, w.LastSegment - w.FirstSegment + 1)).Distinct().Order(),
            Is.EqualTo(Enumerable.Range(0, 2000)));
        foreach (var window in windows) Assert.That(window.Segments.GetRawText().Length, Is.LessThanOrEqualTo(16000));
        foreach (var (previous, next) in windows.Zip(windows.Skip(1)))
        {
            Assert.That(next.FirstSegment, Is.GreaterThan(previous.FirstSegment));
            Assert.That(next.FirstSegment, Is.LessThanOrEqualTo(previous.LastSegment));
            Assert.That(transcript.Segments[previous.LastSegment].EndSeconds - transcript.Segments[next.FirstSegment].StartSeconds,
                Is.GreaterThanOrEqualTo(64.7));
        }
    }

    [Test]
    public void FullPromptOverheadCanFailExplicitlyEvenWhenSegmentFits()
    {
        Assert.That(() => SelectionWindows.Create(Words(1), 1000, 65, _ => 1001),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("full prompt limit"));
    }

    [Test]
    public void TrulyInsufficientBudgetFailsInsteadOfSilentlyDroppingBoundaryContext() =>
        Assert.That(() => SelectionWindows.Create(Words(429), 1000, 65),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("window is too small"));

    private static Transcript Words(int count) => new(count * 0.27, "en", "tiny", "word estimates",
        Enumerable.Range(0, count).Select(i => new TranscriptSegment(Math.Round(i * 0.27, 2), Math.Round((i + 1) * 0.27, 2), "spoken.")).ToArray(), []);
}