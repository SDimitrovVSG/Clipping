using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;

namespace Clipping.Tests;

internal static class TestData
{
    internal static ClipSelectionSettings Settings => new(3, 15, 40, 25);
    internal static Transcript Transcript => new(120, "en", "tiny", "word estimates",
        Enumerable.Range(0, 12).Select(i => new TranscriptSegment(i * 10, (i + 1) * 10, $"This is sentence {i}.")).ToArray(), []);
    internal static ClipCandidate Clip => new(Guid.NewGuid(), 0, 20, "A story", "Two sentences",
        "This is sentence 0.", "Educational explanation", 8, "This is sentence 0.", 0, 1);
    internal static ClipSelectionResult Selection => new("safe", Settings, [Clip], []);
    internal static Dictionary<string, object?> Proposal => new()
    {
        ["rangeId"] = ClipRanges.Create(Transcript, Settings, 0, 11).Single(r => r.StartSegment == 0 && r.EndSegment == 1).RangeId,
        ["title"] = "A story", ["description"] = "Two sentences", ["openingHook"] = "This is sentence 0.",
        ["reason"] = "Educational explanation", ["sourceQuote"] = "This is sentence 0.", ["engagementScore"] = 8
    };
    internal static string Response(params Dictionary<string, object?>[] proposals) => JsonSerializer.Serialize(new { clips = proposals });
    internal static string OutputMetadata(double duration = 20) => JsonSerializer.Serialize(new
    {
        streams = new object[]
        {
            new { codec_type = "video", codec_name = "h264", width = 1080, height = 1920, pix_fmt = "yuv420p", sample_aspect_ratio = "1:1", duration = VideoCommands.Number(duration) },
            new { codec_type = "audio", codec_name = "aac", duration = VideoCommands.Number(duration) }
        },
        format = new { duration = VideoCommands.Number(duration) }
    });
    internal static VideoJob ReadyJob()
    {
        var job = new VideoJob(Guid.NewGuid(), "saved", null, "safe", "tiny");
        job.RestoreTranscript(Transcript);
        job.RestoreSelection(Selection);
        return job;
    }
}

internal sealed class TestEnvironment(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Clipping";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = root;
    public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
