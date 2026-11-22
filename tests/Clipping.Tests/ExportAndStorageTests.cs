using System.IO.Compression;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Integration")]
public class ExportAndStorageTests
{
    private string root = null!;
    private JobStorage storage = null!;

    [SetUp]
    public void CreateOwnedStorage()
    {
        root = Path.Combine(Path.GetTempPath(), "local-shorts-storage-tests-" + Guid.NewGuid().ToString("N"));
        storage = new(Options.Create(new LocalOptions { StorageDirectory = root }), new TestEnvironment(root));
    }

    [TearDown]
    public void DeleteOnlyOwnedStorage()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task DuplicateUnsafeTitlesProduceUniqueZipNamesAndExactBytes()
    {
        var fixture = await CreateRenderAsync();
        var export = new ClipExportService(storage);
        var output = await export.CreateAsync(fixture.Id, fixture.Result, CancellationToken.None);
        Assert.That(output, Is.Not.Null);
        var temporary = output.Name;
        await using (output)
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
            Assert.That(zip.Entries, Has.Count.EqualTo(2));
            for (var index = 0; index < zip.Entries.Count; index++)
            {
                Assert.That(zip.Entries[index].FullName, Is.EqualTo($"short-{index + 1:00}-{fixture.Result.Clips[index].Id:N}.mp4"));
                await using var entry = zip.Entries[index].Open();
                using var contents = new MemoryStream();
                await entry.CopyToAsync(contents);
                Assert.That(contents.ToArray(), Is.EqualTo(fixture.Bytes[index]));
            }
            Assert.That(File.Exists(temporary), Is.True);
        }
        Assert.That(File.Exists(temporary), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MissingOrChangedClipFailsWholeExportAndCapacityRecovers(bool delete)
    {
        var fixture = await CreateRenderAsync();
        var export = new ClipExportService(storage);
        var last = fixture.Paths[1];
        if (delete) File.Delete(last);
        else await File.WriteAllBytesAsync(last, [1]);
        Assert.That(async () => { await using var output = await export.CreateAsync(fixture.Id, fixture.Result, CancellationToken.None); }, Throws.TypeOf<ProcessingException>());
        await File.WriteAllBytesAsync(last, fixture.Bytes[1]);
        await using var recovered = await export.CreateAsync(fixture.Id, fixture.Result, CancellationToken.None);
        Assert.That(recovered, Is.Not.Null);
    }

    [Test]
    public async Task CancelledExportDoesNotOpenInputsAndNextRequestStillWorks()
    {
        var fixture = await CreateRenderAsync();
        var export = new ClipExportService(storage);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.That(async () => { await using var output = await export.CreateAsync(fixture.Id, fixture.Result, cancellation.Token); }, Throws.InstanceOf<OperationCanceledException>());
        await using var retry = await export.CreateAsync(fixture.Id, fixture.Result, CancellationToken.None);
        Assert.That(retry, Is.Not.Null);
    }

    [Test]
    public async Task CancellationDuringCopyDeletesPartialArchiveAndReleasesCapacity()
    {
        var fixture = await CreateRenderAsync();
        var export = new ClipExportService(storage);
        var before = Directory.GetFiles(Path.GetTempPath(), "local-shorts-*.zip").ToHashSet(StringComparer.OrdinalIgnoreCase);
        using (var large = new FileStream(fixture.Paths[0], FileMode.Open, FileAccess.Write)) large.SetLength(64 * 1024 * 1024);
        var result = fixture.Result with { Clips = [fixture.Result.Clips[0] with { Bytes = 64 * 1024 * 1024 }] };
        using var cancellation = new CancellationTokenSource();
        var copying = export.CreateAsync(fixture.Id, result, cancellation.Token);
        cancellation.Cancel();
        Assert.That(async () => { await using var output = await copying; }, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(Directory.GetFiles(Path.GetTempPath(), "local-shorts-*.zip").Except(before, StringComparer.OrdinalIgnoreCase), Is.Empty);
        await File.WriteAllBytesAsync(fixture.Paths[0], fixture.Bytes[0]);
        await using var recovered = await export.CreateAsync(fixture.Id, fixture.Result, CancellationToken.None);
        Assert.That(recovered, Is.Not.Null);
    }

    [Test]
    public void PublicStorageCannotBeConfiguredUnderWwwroot() =>
        Assert.That(() => new JobStorage(Options.Create(new LocalOptions { StorageDirectory = Path.Combine(root, "wwwroot", "data") }), new TestEnvironment(root)), Throws.TypeOf<InvalidOperationException>());

    [Test]
    public async Task AtomicSavedJsonRejectsUnknownNamesAndCancelledOverwriteKeepsPreviousData()
    {
        var id = Guid.NewGuid();
        await storage.SaveJsonAsync(id, "candidates.json", new { marker = "verified" }, CancellationToken.None);
        var target = Path.Combine(storage.DirectoryFor(id), "candidates.json");
        var original = await File.ReadAllTextAsync(target);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.That(async () => await storage.SaveJsonAsync(id, "candidates.json", new { marker = "cancelled" }, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await File.ReadAllTextAsync(target), Is.EqualTo(original));
        Assert.That(File.Exists(target + ".tmp"), Is.False);
        Assert.That(async () => await storage.SaveJsonAsync(id, "..\\outside.json", new { marker = "invalid" }, CancellationToken.None), Throws.ArgumentException);
    }

    private async Task<RenderFixture> CreateRenderAsync()
    {
        var id = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var batch = Path.Combine(storage.DirectoryFor(id), "renders", generation.ToString("N"));
        Directory.CreateDirectory(batch);
        var bytes = new[] { Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray(), new byte[] { 7, 3, 9, 4 } };
        var clips = bytes.Select((data, i) => new RenderedClip(Guid.NewGuid(), "..\\same title", i * 20, (i + 1) * 20, 20, 8, data.Length)).ToArray();
        var paths = clips.Select(clip => Path.Combine(batch, clip.Id.ToString("N") + ".mp4")).ToArray();
        for (var i = 0; i < paths.Length; i++) await File.WriteAllBytesAsync(paths[i], bytes[i]);
        return new(id, new(generation, new(), clips), paths, bytes);
    }
    private sealed record RenderFixture(Guid Id, VideoRenderResult Result, string[] Paths, byte[][] Bytes);
}