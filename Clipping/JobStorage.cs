using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Clipping;

public sealed class JobStorage
{
    private readonly string root;
    private readonly long maxBytes;
    public JobStorage(IOptions<LocalOptions> options, IWebHostEnvironment environment)
    {
        root = Path.GetFullPath(options.Value.StorageDirectory, environment.ContentRootPath);
        var webRoot = Path.GetFullPath(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"));
        if (root.Equals(webRoot, StringComparison.OrdinalIgnoreCase)
            || root.StartsWith(webRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StorageDirectory must be outside wwwroot.");
        maxBytes = options.Value.MaxUploadBytes;
        Directory.CreateDirectory(root);
    }
    public async Task SaveJsonAsync<T>(Guid id, string fileName, T value, CancellationToken token)
    {
        if (fileName is not ("candidates.json" or "renders.json" or "manual.json")) throw new ArgumentException("Unsupported job artifact.", nameof(fileName));
        var target = Path.Combine(DirectoryFor(id), fileName);
        var temporary = target + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(output, value, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
    private string? SavedSource(Guid id, bool manual = false)
    {
        var directory = Path.Combine(root, id.ToString("N"));
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return null;
        var sources = new[] { ".mp4", ".mov", ".mkv", ".webm", ".avi" }
            .Select(extension => Path.Combine(directory, "source" + extension)).Where(File.Exists).ToArray();
        var transcript = Path.Combine(directory, manual ? "manual.json" : "transcript.json");
        if (sources.Length != 1 || !File.Exists(transcript)
            || File.GetAttributes(sources[0]).HasFlag(FileAttributes.ReparsePoint) || File.GetAttributes(transcript).HasFlag(FileAttributes.ReparsePoint)) return null;
        return sources[0];
    }
    public IReadOnlyList<SavedTranscript> ListSaved()
    {
        var result = new List<SavedTranscript>();
        foreach (var directory in Directory.EnumerateDirectories(root).Take(1000))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) || SavedSource(id) is null) continue;
            var info = new FileInfo(Path.Combine(directory, "transcript.json"));
            if (info.Length is > 0 and <= 32 * 1024 * 1024) result.Add(new(id, info.LastWriteTimeUtc, info.Length));
        }
        return result.OrderByDescending(s => s.SavedAt).ToArray();
    }
    public async Task<(Transcript Transcript, string SourcePath)?> ReadSavedAsync(Guid id, int maxDuration, CancellationToken token)
    {
        var source = SavedSource(id);
        if (source is null) return null;
        var target = Path.Combine(root, id.ToString("N"), "transcript.json");
        await using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (input.Length is <= 0 or > 32 * 1024 * 1024) throw new ProcessingException("Saved transcript exceeds the supported file size.");
        var result = await JsonSerializer.DeserializeAsync<Transcript>(input, new JsonSerializerOptions(JsonSerializerDefaults.Web), token)
            ?? throw new ProcessingException("Saved transcript is empty.");
        TranscriptValidation.Validate(result, maxDuration);
        return (result, source);
    }
    public async Task<ClipSelectionResult> ReadSavedSelectionAsync(Guid id, Transcript transcript, CancellationToken token)
    {
        var target = Path.Combine(root, id.ToString("N"), "candidates.json");
        if (!File.Exists(target) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            throw new ProcessingException("Saved suggestions are missing or are a filesystem link. Restore only the transcript and analyze again.");
        await using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (input.Length is <= 0 or > 2 * 1024 * 1024) throw new ProcessingException("Saved suggestions exceed supported size limits.");
        var result = await JsonSerializer.DeserializeAsync<ClipSelectionResult>(input, new JsonSerializerOptions(JsonSerializerDefaults.Web), token)
            ?? throw new ProcessingException("Saved suggestions are empty.");
        ClipCandidateParser.ValidateSaved(result, transcript);
        return result;
    }
    public string PublishRender(Guid id, string staging, Guid generation)
    {
        var target = Path.Combine(DirectoryFor(id), "renders", generation.ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(staging, target);
        return target;
    }
    public async Task<VideoRenderResult> ReadSavedRenderAsync(Guid id, ClipSelectionResult selection, CancellationToken token)
        => await ReadRenderAsync(id, selection.Candidates.Select(VideoClipRange.FromCandidate).ToArray(), token);

    public async Task<VideoRenderResult> ReadManualRenderAsync(Guid id, ManualClipPlan plan, CancellationToken token)
    {
        if (plan.Clips.Count == 0) throw new ProcessingException("This manual video has no saved rendered ranges. Restore the source instead.");
        var render = await ReadRenderAsync(id, VideoClipRange.FromManual(plan), token);
        if (render.Settings.Captions?.Enabled == true || render.Settings.Strategy is not (CropStrategy.Center or CropStrategy.Fit))
            throw new ProcessingException("Saved manual framing is invalid. Restore the source and render again.");
        return render;
    }

    public IReadOnlyList<SavedTranscript> ListManual()
    {
        var result = new List<SavedTranscript>();
        foreach (var directory in Directory.EnumerateDirectories(root).Take(1000))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) || SavedSource(id, true) is null) continue;
            var info = new FileInfo(Path.Combine(directory, "manual.json"));
            if (info.Length is > 0 and <= 65536) result.Add(new(id, info.LastWriteTimeUtc, info.Length));
        }
        return result.OrderByDescending(s => s.SavedAt).ToArray();
    }

    public async Task<(ManualClipPlan Plan, string SourcePath)?> ReadManualAsync(Guid id, int maxDuration, CancellationToken token)
    {
        var source = SavedSource(id, true);
        if (source is null) return null;
        await using var input = new FileStream(Path.Combine(root, id.ToString("N"), "manual.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 65536) throw new ProcessingException("Saved manual ranges exceed supported limits.");
        var plan = await JsonSerializer.DeserializeAsync<ManualClipPlan>(input, new JsonSerializerOptions(JsonSerializerDefaults.Web), token)
            ?? throw new ProcessingException("Saved manual ranges are empty.");
        plan.Validate(maxDuration);
        return (plan, source);
    }

    private async Task<VideoRenderResult> ReadRenderAsync(Guid id, IReadOnlyList<VideoClipRange> ranges, CancellationToken token)
    {
        var target = Path.Combine(root, id.ToString("N"), "renders.json");
        if (!File.Exists(target) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            throw new ProcessingException("Saved render manifest is missing or unsafe. Restore suggestions and render again.");
        await using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (input.Length is <= 0 or > 2 * 1024 * 1024) throw new ProcessingException("Saved render manifest exceeds supported limits.");
        var result = await JsonSerializer.DeserializeAsync<VideoRenderResult>(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }, token)
            ?? throw new ProcessingException("Saved render manifest is empty.");
        if (result.GenerationId == Guid.Empty || result.Settings is null || !result.Settings.IsValid || result.Clips is null
            || result.Clips.Count != ranges.Count || result.Clips.Select(c => c?.Id).Distinct().Count() != result.Clips.Count
            || result.Warnings?.Count > 1000 || result.Warnings?.Any(w => w is null || w.Length > 1000) == true)
            throw new ProcessingException("Saved render metadata is invalid. Restore suggestions and render again.");
        for (var index = 0; index < result.Clips.Count; index++)
        {
            var clip = result.Clips[index];
            var candidate = ranges[index];
            if (clip is null || clip.Id != candidate.Id || clip.StartSeconds != candidate.StartSeconds || clip.EndSeconds != candidate.EndSeconds
                || clip.DurationSeconds != candidate.DurationSeconds || clip.Title != candidate.Title || clip.EngagementScore != candidate.EngagementScore
                || clip.Bytes <= 0)
                throw new ProcessingException("Saved videos do not match the current suggestions. Restore suggestions and render again.");
            var path = RenderedPath(id, result.GenerationId, clip.Id)
                ?? throw new ProcessingException("Saved MP4 is missing or unsafe. Restore suggestions and render again.");
            if (new FileInfo(path).Length != clip.Bytes) throw new ProcessingException("Saved MP4 size changed. Render the suggestions again.");
        }
        return result;
    }
    public string? RenderedPath(Guid id, Guid generation, Guid clip)
    {
        var directory = Path.Combine(root, id.ToString("N"));
        var renders = Path.Combine(directory, "renders");
        var batch = Path.Combine(renders, generation.ToString("N"));
        var target = Path.Combine(batch, clip.ToString("N") + ".mp4");
        if (new[] { directory, renders, batch }.Any(p => !Directory.Exists(p) || File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
            || !File.Exists(target) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) return null;
        return target;
    }
    public async Task<string> SaveAsync(Guid id, IFormFile file, string extension, CancellationToken token)
    {
        var directory = DirectoryFor(id);
        var target = Path.Combine(directory, "source" + extension);
        await using var source = file.OpenReadStream();
        var header = new byte[12];
        var read = await source.ReadAtLeastAsync(header, 12, throwOnEndOfStream: false, cancellationToken: token);
        if (!InputValidation.HasVideoSignature(header.AsSpan(0, read), extension))
            throw new ArgumentException("The file contents do not match the selected video format.");
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await output.WriteAsync(header.AsMemory(0, read), token);
        long total = read;
        var buffer = new byte[81920];
        while ((read = await source.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new ArgumentException("Upload exceeds the configured size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (total != file.Length) throw new ArgumentException("The uploaded file is incomplete.");
        return target;
    }
    public string DirectoryFor(Guid id)
    {
        var directory = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
    public void DeleteWork(Guid id)
    {
        var directory = Path.Combine(root, id.ToString("N"), "work");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    public void Delete(Guid id)
    {
        var directory = Path.Combine(root, id.ToString("N"));
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

public sealed record SavedTranscript(Guid Id, DateTimeOffset SavedAt, long TranscriptBytes);
