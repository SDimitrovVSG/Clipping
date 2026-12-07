using Microsoft.Extensions.Options;

namespace Clipping;

public sealed class WhisperCppTranscriptionService(IProcessRunner runner, IOptions<LocalOptions> settings,
    IWebHostEnvironment environment, ILogger<WhisperCppTranscriptionService> logger) : ITranscriptionService
{
    public static string[] Arguments(string model, string audio, string output, LocalOptions options, string language, bool resetContext = false)
    {
        var arguments = new List<string> { "--model", model, "--file", audio, "--output-json-full", "--output-file", output,
            "--language", language, "--threads", options.WhisperThreads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--max-len", "1", "--split-on-word" };
        // Keep word-token timing without the residual-window segment timestamp decoder.
        if (resetContext) arguments.AddRange(["--max-context", "0", "--no-timestamps"]);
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
            TranscriptChunk result;
            try
            {
                result = await TranscribeChunkAsync(chunk, $"chunk-{chunk.Index:D4}", false);
            }
            catch (WhisperTimestampException ex)
            {
                logger.LogWarning(ex, "Invalid Whisper timing in chunk {Chunk}; retrying only this chunk in short windows with fresh text context", chunk.Index + 1);
                var recovered = new List<TranscriptSegment>();
                var recoveredLanguages = new HashSet<string>(StringComparer.Ordinal);
                // A 26-second core plus two seconds on each side fits Whisper's 30-second audio window.
                var retries = WhisperTranscriptParser.Chunks(chunk.AudioEnd - chunk.AudioStart, 26, 2);
                foreach (var retry in retries)
                {
                    token.ThrowIfCancellationRequested();
                    var absolute = retry with
                    {
                        CoreStart = chunk.AudioStart + retry.CoreStart, CoreEnd = chunk.AudioStart + retry.CoreEnd,
                        AudioStart = chunk.AudioStart + retry.AudioStart, AudioEnd = chunk.AudioStart + retry.AudioEnd
                    };
                    TranscriptChunk part;
                    try
                    {
                        part = await TranscribeChunkAsync(absolute, $"chunk-{chunk.Index:D4}-retry-{retry.Index:D4}", true);
                    }
                    catch (WhisperTimestampException retryError)
                    {
                        throw new ProcessingException($"Whisper timestamp recovery failed for original chunk {chunk.Index + 1}. "
                            + $"The short-window retry also returned invalid timing; no invalid transcript was accepted. {retryError.Message}", retryError);
                    }
                    recoveredLanguages.Add(part.Language);
                    AddStitchWarning(WhisperTranscriptParser.Stitch(recovered, part, absolute));
                }
                result = new(string.Join(",", recoveredLanguages.Order()), recovered);
                var recoveryWarning = $"Whisper returned invalid timing in chunk {chunk.Index + 1}; it was re-transcribed in audio windows of at most 30 seconds with fresh text context and audio-derived word timing instead of segment timestamp decoding. Review synchronization.";
                AddStitchWarning(recoveryWarning);
            }
            languages.UnionWith(result.Language.Split(','));
            AddStitchWarning(WhisperTranscriptParser.Stitch(segments, result, chunk));
            request.Progress(chunk.Index + 1, chunks.Length);
            logger.LogInformation("Transcribed chunk {Chunk}/{Total}: {Segments} segments", chunk.Index + 1, chunks.Length, result.Segments.Count);
        }
        if (segments.Count == 0)
            throw new ProcessingException("No speech was detected. Try a speech-containing video, an explicit language, or a larger Whisper model.");
        return new(request.DurationSeconds, string.Join(",", languages.Order()), request.Model,
            "Whisper word-oriented segment estimates; overlapping chunks align shared speech before stitching.",
            segments.OrderBy(s => s.StartSeconds).ThenBy(s => s.EndSeconds).ToArray(), warnings);

        void AddStitchWarning(string? warning)
        {
            if (warning is not null)
            {
                warnings.Add(warning);
                logger.LogWarning("{Warning}", warning);
            }
        }

        async Task<TranscriptChunk> TranscribeChunkAsync(AudioChunk chunk, string basename, bool resetContext)
        {
            token.ThrowIfCancellationRequested();
            var output = Path.Combine(request.WorkDirectory, basename);
            var audio = output + ".wav";
            try
            {
                await runner.RunAsync(options.FFmpegPath,
                    VideoCommands.AudioChunk(request.AudioPath, audio, chunk.AudioStart, chunk.AudioEnd - chunk.AudioStart),
                    "Audio chunk extraction (FFmpeg)", options.ProcessTimeoutSeconds, token);
                await runner.RunAsync(options.WhisperPath, Arguments(model, audio, output, options, language, resetContext),
                    "Local transcription (whisper.cpp)", options.ProcessTimeoutSeconds, token, request.WorkDirectory);
                var jsonPath = output + ".json";
                if (!File.Exists(jsonPath) || new FileInfo(jsonPath).Length > 16 * 1024 * 1024)
                    throw new ProcessingException("Whisper did not produce a valid-sized JSON transcript.");
                return WhisperTranscriptParser.Parse(await File.ReadAllTextAsync(jsonPath, token), chunk);
            }
            finally
            {
                File.Delete(audio);
                File.Delete(output + ".json");
            }
        }
    }
}