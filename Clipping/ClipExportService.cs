using System.IO.Compression;

namespace Clipping;

public sealed class ClipExportService(JobStorage storage)
{
    private readonly SemaphoreSlim capacity = new(2, 2);
    public async Task<FileStream?> CreateAsync(Guid jobId, VideoRenderResult result, CancellationToken token)
    {
        if (!await capacity.WaitAsync(0, token)) return null;
        var inputs = new List<FileStream>();
        FileStream? output = null;
        try
        {
            // Open every input before writing the archive: missing files must not produce a partial success.
            foreach (var clip in result.Clips)
            {
                var path = storage.RenderedPath(jobId, result.GenerationId, clip.Id)
                    ?? throw new ProcessingException("A rendered MP4 is missing or unsafe. Restore or render the videos again.");
                var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
                inputs.Add(input);
                if (input.Length != clip.Bytes) throw new ProcessingException("A rendered MP4 changed since verification. Render the videos again.");
            }
            output = new FileStream(Path.Combine(Path.GetTempPath(), "local-shorts-" + Guid.NewGuid().ToString("N") + ".zip"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (var index = 0; index < inputs.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry($"short-{index + 1:00}-{result.Clips[index].Id:N}.mp4", CompressionLevel.NoCompression);
                    await using var destination = entry.Open();
                    await inputs[index].CopyToAsync(destination, token);
                }
            }
            token.ThrowIfCancellationRequested();
            output.Position = 0;
            return output;
        }
        catch
        {
            if (output is not null) await output.DisposeAsync();
            throw;
        }
        finally
        {
            foreach (var input in inputs) await input.DisposeAsync();
            capacity.Release();
        }
    }
}