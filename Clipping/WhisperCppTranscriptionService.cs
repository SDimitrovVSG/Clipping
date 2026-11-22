using Microsoft.Extensions.Options;

namespace Clipping;

public sealed class WhisperCppTranscriptionService(IProcessRunner runner, IOptions<LocalOptions> settings,
    IWebHostEnvironment environment, ILogger<WhisperCppTranscriptionService> logger) : ITranscriptionService
{
    public static string[] Arguments(string model, string audio, string output, LocalOptions options, string language)
    {
        var arguments = new List<string> { "--model", model, "--file", audio, "--output-json-full", "--output-file", output,
            "--language", language, "--threads", options.WhisperThreads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--max-len", "1", "--split-on-word" };
        if (!options.WhisperUseGpu) arguments.Add("--no-gpu");
        return arguments.ToArray();
    }

    public async Task<Transcript> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
    {
        var options = settings.Value;
        if (!options.WhisperModels.TryGetValue(request.Model, out var configured))
            throw new ProcessingException("The selected Whisper model is not configured.");
        var model = Path.GetFullPath(configured, environment.ContentRootPath);
        if (!File.Exists(model) || new FileInfo(model).Length == 0)
            throw new ProcessingException("Selected Whisper model file is missing or empty. Download it explicitly and configure its path.");
        var chunks = WhisperTranscriptParser.Chunks(request.DurationSeconds, options.TranscriptionChunkSeconds, options.ChunkOverlapSeconds);
        var segments = new List<TranscriptSegment>();
        var warnings = new List<string>();
        var languages = new HashSet<string>(StringComparer.Ordinal);
        var language = options.WhisperLanguage;
        request.Progress(0, chunks.Length);
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            var audio = Path.Combine(request.WorkDirectory, $"chunk-{chunk.Index:D4}.wav");
            var output = Path.Combine(request.WorkDirectory, $"chunk-{chunk.Index:D4}");
            try
            {
                await runner.RunAsync(options.FFmpegPath,
                    VideoCommands.AudioChunk(request.AudioPath, audio, chunk.AudioStart, chunk.AudioEnd - chunk.AudioStart),
                    "Audio chunk extraction (FFmpeg)", options.ProcessTimeoutSeconds, token);
                await runner.RunAsync(options.WhisperPath, Arguments(model, audio, output, options, language),
                    "Local transcription (whisper.cpp)", options.ProcessTimeoutSeconds, token, request.WorkDirectory);
                var jsonPath = output + ".json";
                if (!File.Exists(jsonPath) || new FileInfo(jsonPath).Length > 16 * 1024 * 1024)
                    throw new ProcessingException("Whisper did not produce a valid-sized JSON transcript.");
                var result = WhisperTranscriptParser.Parse(await File.ReadAllTextAsync(jsonPath, token), chunk);
                languages.Add(result.Language);
                var warning = WhisperTranscriptParser.Stitch(segments, result, chunk);
                if (warning is not null)
                {
                    warnings.Add(warning);
                    logger.LogWarning("{Warning}", warning);
                }
                request.Progress(chunk.Index + 1, chunks.Length);
                logger.LogInformation("Transcribed chunk {Chunk}/{Total}: {Segments} segments", chunk.Index + 1, chunks.Length, result.Segments.Count);
            }
            finally
            {
                File.Delete(audio);
                File.Delete(output + ".json");
            }
        }
        if (segments.Count == 0)
            throw new ProcessingException("No speech was detected. Try a speech-containing video, an explicit language, or a larger Whisper model.");
        return new(request.DurationSeconds, string.Join(",", languages.Order()), request.Model,
            "Whisper word-oriented segment estimates; overlapping chunks align shared speech before stitching.",
            segments.OrderBy(s => s.StartSeconds).ThenBy(s => s.EndSeconds).ToArray(), warnings);
    }
}