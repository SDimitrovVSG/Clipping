using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed record DependencyStatus(string Name, bool Available, string Message, string Setup);
public sealed record SystemStatus(bool Ready, string Phase, long MaxUploadBytes, string OllamaModel,
    string DefaultWhisperModel, string[] WhisperModels, string[] OllamaModels, DependencyStatus[] Dependencies,
    bool TranscriptionReady, bool YouTubeReady, bool ClipSelectionReady, ClipSelectionSettings ClipSelection, bool RenderingReady);

public sealed class DependencyChecker(IOptions<LocalOptions> settings, IWebHostEnvironment environment,
    ProcessRunner runner, OllamaClient ollama, ILogger<DependencyChecker> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private SystemStatus? cached;
    private DateTimeOffset checkedAt;

    public async Task<SystemStatus> CheckAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (cached is not null && DateTimeOffset.UtcNow - checkedAt < TimeSpan.FromSeconds(30)) return cached;
            var options = settings.Value;
            var ffmpeg = runner.ProbeAsync(options.FFmpegPath, "-version", token);
            var ffprobe = runner.ProbeAsync(options.FFprobePath, "-version", token);
            var downloader = runner.ProbeAsync(options.YtDlpPath, "--version", token);
            var deno = runner.ProbeAsync(options.DenoPath, "--version", token);
            var whisper = runner.ProbeAsync(options.WhisperPath, "--help", token);
            await Task.WhenAll(ffmpeg, ffprobe, downloader, deno, whisper);
            var statuses = new List<DependencyStatus>
            {
                new("FFmpeg", ffmpeg.Result.Available, ffmpeg.Result.Message, "Install FFmpeg with libass support; set Local:FFmpegPath."),
                new("ffprobe", ffprobe.Result.Available, ffprobe.Result.Message, "Install ffprobe (included with FFmpeg); set Local:FFprobePath."),
                new("yt-dlp", downloader.Result.Available, downloader.Result.Message, "Install yt-dlp; set Local:YtDlpPath. YouTube may also require a supported JavaScript runtime."),
                new("Deno", deno.Result.Available, deno.Result.Message, "Install Deno for yt-dlp's YouTube JavaScript support; set Local:DenoPath."),
                new("whisper.cpp", whisper.Result.Available, whisper.Result.Message, "Install/build whisper.cpp whisper-cli; set Local:WhisperPath.")
            };
            foreach (var (name, path) in options.WhisperModels)
            {
                var present = File.Exists(Path.GetFullPath(path, environment.ContentRootPath));
                statuses.Add(new($"Whisper model: {name}", present, present ? "Model file found. Compatibility is checked during transcription." : "Model file missing.",
                    "Download a whisper.cpp GGML model explicitly; configure Local:WhisperModels. Use multilingual models for languages other than English."));
            }
            string[] models = [];
            try
            {
                using var document = await ollama.JsonAsync("/api/tags", null, 5, token);
                models = OllamaClient.LocalModels(document.RootElement);
                var found = models.Contains(options.OllamaModel, StringComparer.Ordinal) || models.Contains(options.OllamaModel + ":latest", StringComparer.Ordinal);
                statuses.Add(new("Ollama", true, "Local server is running.", "Run ollama serve locally."));
                statuses.Add(new("Ollama model", found, found ? "Configured local model is installed." : "Configured local model is not installed.",
                    "Explicitly run ollama pull <model> for a local model and set Local:OllamaModel. Cloud models are not supported."));
            }
            catch (Exception ex) when (ex is ProcessingException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                logger.LogWarning(ex, "Ollama availability check failed");
                statuses.Add(new("Ollama", false, "Local server is unavailable or returned an invalid response.", "Install/start Ollama; check Local:OllamaAddress and pull a local model."));
            }
            var required = statuses.Where(s => !s.Name.StartsWith("Whisper model:", StringComparison.Ordinal)
                || s.Name == $"Whisper model: {options.DefaultWhisperModel}");
            var transcriptionReady = ffmpeg.Result.Available && ffprobe.Result.Available && whisper.Result.Available
                && statuses.Single(s => s.Name == $"Whisper model: {options.DefaultWhisperModel}").Available;
            var selectionReady = statuses.Any(s => s.Name == "Ollama model" && s.Available);
            cached = new(required.All(s => s.Available), "Phase 7: tested local pipeline, bounded restoration and cancellable exports.", options.MaxUploadBytes,
                options.OllamaModel, options.DefaultWhisperModel, options.WhisperModels.Keys.ToArray(), models, statuses.ToArray(),
                transcriptionReady, transcriptionReady && downloader.Result.Available && deno.Result.Available, selectionReady, options.ClipSelection,
                ffmpeg.Result.Available && ffprobe.Result.Available);
            checkedAt = DateTimeOffset.UtcNow;
            foreach (var status in statuses.Where(s => !s.Available))
                logger.LogWarning("{Dependency}: {Message} {Setup}", status.Name, status.Message, status.Setup);
            return cached;
        }
        finally { gate.Release(); }
    }
}