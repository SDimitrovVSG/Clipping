using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class VideoAndCaptionTests
{
    [TestCase("bg-BG")]
    [TestCase("de-DE")]
    public void CommandsKeepPathsAsArgumentsAndUseInvariantSourceTimes(string culture)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var clip = TestData.Clip with { StartSeconds = 10.125, EndSeconds = 30.625 };
            var commands = VideoCommands.Render(@"C:\Videos\a video;name.mkv", @"C:\Output\short.mp4", clip, new(CropStrategy.Manual, 0.25, 0.75), 4);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(commands[Array.IndexOf(commands, "-ss") + 1], Is.EqualTo("10.125"));
                Assert.That(commands[Array.IndexOf(commands, "-t") + 1], Is.EqualTo("20.5"));
                Assert.That(commands[Array.IndexOf(commands, "-i") + 1], Is.EqualTo(@"C:\Videos\a video;name.mkv"));
                Assert.That(commands, Does.Contain("0:V:0"));
                Assert.That(commands, Does.Contain("0:a:0"));
                Assert.That(commands, Does.Contain("file,pipe"));
                Assert.That(commands, Does.Contain("libx264"));
                Assert.That(commands, Does.Contain("aac"));
                Assert.That(commands, Does.Contain("yuv420p"));
                Assert.That(commands[Array.IndexOf(commands, "-vf") + 1], Does.Contain("*0.25/2").And.Contain("*0.75/2").And.Contain("setsar=1,fps=30"));
            }
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Test]
    public void CenterCropIgnoresManualPositionsAndSubtitlesFollowTheCrop()
    {
        var basename = new string('a', 32) + ".ass";
        Assert.That(VideoCommands.CropFilter(new(CropStrategy.Center, 0, 1)), Is.EqualTo(VideoCommands.CropFilter(new())));
        var args = VideoCommands.Render("source.mkv", "output.mp4", TestData.Clip, new(), 4, basename);
        Assert.That(args[Array.IndexOf(args, "-vf") + 1], Is.EqualTo(VideoCommands.CropFilter(new()) + ",ass=filename=" + basename));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FitPreservesFullPictureAndAppliesCaptionsAfterBlackPadding(bool captions)
    {
        var settings = new VideoRenderSettings(CropStrategy.Fit, 0, 1, new(captions));
        var basename = new string('a', 32) + ".ass";
        var args = VideoCommands.Render("source.mkv", "output.mp4", TestData.Clip, settings, 4, captions ? basename : null);
        var expected = "scale=trunc(iw*sar/2)*2:ih,setsar=1,scale=1080:1920:force_original_aspect_ratio=decrease:force_divisible_by=2,"
            + "pad=1080:1920:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps=30";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.IsValid, Is.True);
            Assert.That(VideoCommands.CropFilter(settings), Is.EqualTo(expected));
            Assert.That(VideoCommands.CropFilter(settings with { HorizontalPosition = 1, VerticalPosition = 0 }), Is.EqualTo(expected));
            Assert.That(args[Array.IndexOf(args, "-vf") + 1], Is.EqualTo(expected + (captions ? ",ass=filename=" + basename : "")));
        }
    }

    [TestCase(CropStrategy.Center)]
    [TestCase(CropStrategy.Manual)]
    [TestCase(CropStrategy.Fit)]
    public void FramingModeAndCaptionSettingsSurviveSavedJsonRoundTrip(CropStrategy strategy)
    {
        var settings = new VideoRenderSettings(strategy, 0.25, 0.75, new(true));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(settings, options);
        var restored = JsonSerializer.Deserialize<VideoRenderSettings>(json, options);
        Assert.That(restored, Is.EqualTo(settings));
        Assert.That(restored!.IsValid, Is.True);
        Assert.That(new VideoRenderSettings().Strategy, Is.EqualTo(CropStrategy.Center));
    }

    [TestCase("..\\captions.ass")]
    [TestCase("a.ass,drawtext=text=unsafe")]
    [TestCase("C:\\captions.ass")]
    public void SubtitleFilterAcceptsOnlyGeneratedBasenames(string subtitle) =>
        Assert.That(() => VideoCommands.Render("source", "output", TestData.Clip, new(), 4, subtitle), Throws.ArgumentException);

    [TestCase(-0.01)]
    [TestCase(1.01)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void InvalidCropPositionsCannotReachEncoding(double position) =>
        Assert.That(() => VideoCommands.CropFilter(new(CropStrategy.Manual, position, 0.5)), Throws.ArgumentException);

    [TestCase(20)]
    [TestCase(20.15)]
    [TestCase(19.85)]
    public void RenderedDurationsWithin150MillisecondsAreAccepted(double duration) =>
        Assert.That(() => FFmpegVideoGenerationService.ValidateOutput(TestData.OutputMetadata(duration), 20), Throws.Nothing);

    [TestCase(20.151)]
    [TestCase(19.849)]
    public void RenderedDurationsOutside150MillisecondsAreRejected(double duration) =>
        Assert.That(() => FFmpegVideoGenerationService.ValidateOutput(TestData.OutputMetadata(duration), 20), Throws.TypeOf<ProcessingException>());

    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(0)]
    [TestCase(-1)]
    public void InvalidExpectedDurationCannotBypassOutputValidation(double duration) =>
        Assert.That(() => FFmpegVideoGenerationService.ValidateOutput(TestData.OutputMetadata(), duration), Throws.TypeOf<ProcessingException>());

    [TestCase("codec_name", "hevc")]
    [TestCase("sample_aspect_ratio", "2:1")]
    [TestCase("pix_fmt", "yuv444p")]
    [TestCase("duration", "NaN")]
    public void WrongRenderedCodecPixelShapeOrDurationFails(string key, string value)
    {
        var metadata = JsonNode.Parse(TestData.OutputMetadata())!;
        metadata["streams"]![0]![key] = value;
        Assert.That(() => FFmpegVideoGenerationService.ValidateOutput(metadata.ToJsonString(), 20), Throws.TypeOf<ProcessingException>());
    }

    [TestCase("not json")]
    [TestCase("{}")]
    [TestCase("{\"streams\":[]}")]
    public void IncompleteProbeMetadataReportsAProcessingError(string metadata) =>
        Assert.That(() => FFmpegVideoGenerationService.ValidateOutput(metadata, 20), Throws.TypeOf<ProcessingException>());

    [TestCase(CaptionPosition.Top, 420)]
    [TestCase(CaptionPosition.Center, 960)]
    [TestCase(CaptionPosition.Bottom, 1500)]
    public void CaptionsUseOriginalWordTimesAndConfiguredSafeAnchor(CaptionPosition position, int y)
    {
        var transcript = new Transcript(20, "en", "tiny", "word estimates", [new(10, 10.4, "One"), new(10.5, 10.9, "two"), new(11, 11.5, "three.")], []);
        var clip = TestData.Clip with { StartSeconds = 10, EndSeconds = 15, StartSegment = 0, EndSegment = 2 };
        var ass = AssCaptions.Create(transcript, clip, new(true, Position: position)).Ass;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ass, Does.Contain("Dialogue: 0,0:00:00.00,0:00:00.40"));
            Assert.That(ass, Does.Contain("Dialogue: 0,0:00:00.50,0:00:00.90"));
            Assert.That(ass, Does.Contain("{\\1c&H00FFFF&}One {\\1c&HFFFFFF&}two"));
            Assert.That(ass, Does.Contain("{\\1c&HFFFFFF&}One {\\1c&H00FFFF&}two"));
            Assert.That(ass, Does.Contain($"\\pos(540,{y})"));
            Assert.That(ass.Split('\n').Count(line => line.StartsWith("Dialogue:", StringComparison.Ordinal)), Is.EqualTo(3));
        }
    }

    [Test]
    public void UntimedSentenceCaptionsFailRatherThanInventWordTiming() =>
        Assert.That(() => AssCaptions.Create(TestData.Transcript, TestData.Clip, new(true)), Throws.TypeOf<ProcessingException>().With.Message.Contains("untimed multi-word"));

    [Test]
    public void AssColorAndTimeSerializationIsExact()
    {
        Assert.That(AssCaptions.Color("#12ABEF"), Is.EqualTo("&HEFAB12&"));
        Assert.That(AssCaptions.Time(360001), Is.EqualTo("1:00:00.01"));
    }
}