namespace Clipping;

public sealed class LocalOptions
{
    public long MaxUploadBytes { get; set; } = 536870912;
    public int MaxJobs { get; set; } = 100;
    public int RetentionHours { get; set; } = 24;
    public string StorageDirectory { get; set; } = "data";
    public int ToolTimeoutSeconds { get; set; } = 10;
    public string FFmpegPath { get; set; } = "ffmpeg";
    public string FFprobePath { get; set; } = "ffprobe";
    public string YtDlpPath { get; set; } = "yt-dlp";
    public string DenoPath { get; set; } = "deno";
    public string WhisperPath { get; set; } = "whisper-cli";
    public string OllamaAddress { get; set; } = "http://127.0.0.1:11434";
    public string OllamaModel { get; set; } = "qwen3:4b";
    public string DefaultWhisperModel { get; set; } = "base";
    public Dictionary<string, string> WhisperModels { get; set; } = new();
    public int MaxVideoDurationSeconds { get; set; } = 14400;
    public int ProcessTimeoutSeconds { get; set; } = 1800;
    public int DownloadTimeoutSeconds { get; set; } = 900;
    public int TranscriptionChunkSeconds { get; set; } = 600;
    public int ChunkOverlapSeconds { get; set; } = 2;
    public int WhisperThreads { get; set; } = 4;
    public bool WhisperUseGpu { get; set; }
    public string WhisperLanguage { get; set; } = "auto";
    public int OllamaTimeoutSeconds { get; set; } = 600;
    public int SelectionWindowCharacters { get; set; } = 16000;
    public int OllamaContextSize { get; set; } = 16384;
    public int OllamaOutputTokens { get; set; } = 4096;
    public ClipSelectionSettings ClipSelection { get; set; } = new(3, 15, 60, 30);
    public int RenderThreads { get; set; } = 4;
}