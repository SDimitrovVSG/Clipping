namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class InputAndTimestampTests
{
    [TestCase("https://youtu.be/abcdefghijk")]
    [TestCase("https://www.youtube.com/watch?v=abcdefghijk&t=20")]
    [TestCase("https://www.youtube.com/shorts/abcdefghijk")]
    public void AuthorizedUrlShapesNormalizeToOnlyTheVideoId(string url) =>
        Assert.That(InputValidation.NormalizeYouTubeUrl(url), Is.EqualTo("https://www.youtube.com/watch?v=abcdefghijk"));

    [TestCase("http://youtube.com/watch?v=abcdefghijk")]
    [TestCase("https://youtube.com.evil.example/watch?v=abcdefghijk")]
    [TestCase("https://localhost/watch?v=abcdefghijk")]
    [TestCase("https://user@youtube.com/watch?v=abcdefghijk")]
    [TestCase("https://youtube.com:444/watch?v=abcdefghijk")]
    [TestCase("https://youtube.com/watch?v=abcdefghijk&v=zyxwvutsrqp")]
    [TestCase("https://youtu.be/../invalid")]
    public void UnsupportedUrlsAreRejected(string url) => Assert.That(() => InputValidation.NormalizeYouTubeUrl(url), Throws.ArgumentException);

    [TestCase("video.MP4", 100, ".mp4")]
    [TestCase("..\\..\\video.mkv", 100, ".mkv")]
    public void OriginalFileNameIsReducedToAnApprovedExtension(string name, long bytes, string extension) =>
        Assert.That(InputValidation.ValidateFileName(name, bytes, 100), Is.EqualTo(extension));

    [TestCase("video.mp4", 0)]
    [TestCase("video.mp4", 101)]
    [TestCase("video.exe", 10)]
    [TestCase("video.mp4.exe", 10)]
    public void InvalidFileSizesOrExtensionsAreRejected(string name, long bytes) =>
        Assert.That(() => InputValidation.ValidateFileName(name, bytes, 100), Throws.ArgumentException);

    [Test]
    public void SignatureMustMatchTheDeclaredContainer()
    {
        byte[] mp4 = [0, 0, 0, 24, 102, 116, 121, 112, 105, 115, 111, 109];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(InputValidation.HasVideoSignature(mp4, ".mp4"), Is.True);
            Assert.That(InputValidation.HasVideoSignature(mp4, ".avi"), Is.False);
            Assert.That(InputValidation.HasVideoSignature(mp4.AsSpan(0, 8), ".mp4"), Is.False);
            Assert.That(InputValidation.HasVideoSignature([0x1a, 0x45, 0xdf, 0xa3], ".mkv"), Is.True);
        }
    }

    [TestCase("http://127.0.0.1:11434", true)]
    [TestCase("http://[::1]:11434", true)]
    [TestCase("http://localhost:11434", true)]
    [TestCase("http://remote.example:11434", false)]
    [TestCase("https://localhost:11434", false)]
    [TestCase("http://user@localhost:11434", false)]
    [TestCase("http://localhost:11434/path", false)]
    public void OllamaAddressMustBePlainLoopbackHttp(string address, bool expected) => Assert.That(InputValidation.IsLocalServer(address), Is.EqualTo(expected));

    [TestCase(-1, 10)]
    [TestCase(10, 9)]
    [TestCase(0, 121)]
    [TestCase(double.NaN, 10)]
    [TestCase(0, double.PositiveInfinity)]
    public void InvalidTranscriptIntervalsFailExplicitly(double start, double end)
    {
        var transcript = TestData.Transcript with { Segments = [new(start, end, "Word.")] };
        Assert.That(() => TranscriptValidation.Validate(transcript, 120), Throws.TypeOf<ProcessingException>());
    }

    [Test]
    public void EmptyOrUnorderedTranscriptIsNotAccepted()
    {
        Assert.That(() => TranscriptValidation.Validate(TestData.Transcript with { Segments = [] }, 120), Throws.TypeOf<ProcessingException>());
        Assert.That(() => TranscriptValidation.Validate(TestData.Transcript with { Segments = TestData.Transcript.Segments.Reverse().ToArray() }, 120), Throws.TypeOf<ProcessingException>());
    }
}