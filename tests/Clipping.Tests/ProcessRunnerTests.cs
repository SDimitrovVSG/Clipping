using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Clipping.Tests;

[TestFixture]
[Category("Integration")]
[Platform("Win")]
public class ProcessRunnerTests
{
    private string root = null!;
    private ProcessRunner runner = null!;
    private static string PowerShell => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    [SetUp]
    public void CreateOwnedProcessWorkingDirectory()
    {
        root = Path.Combine(Path.GetTempPath(), "local-shorts-process-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        runner = new(Options.Create(new LocalOptions()), new TestEnvironment(root), NullLogger<ProcessRunner>.Instance);
    }

    [TearDown]
    public void RemoveOnlyOwnedWorkingDirectory()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task StdoutAndLargeStderrAreDrainedWithoutDeadlock()
    {
        var result = await Run("[Console]::Error.Write(('x' * 100000)); [Console]::Write('READY')");
        Assert.That(result, Is.EqualTo("READY"));
    }

    [Test]
    public void ExcessStdoutIsAnExplicitFailure() =>
        Assert.That(async () => await Run("[Console]::Write('abcdef')", outputLimit: 3), Throws.TypeOf<ProcessingException>().With.Message.Contains("too much output"));

    [Test]
    public void FailedToolDoesNotExposeItsPrivateDiagnostics()
    {
        var error = Assert.ThrowsAsync<ProcessingException>(async () => await Run("[Console]::Error.Write('private diagnostic C:\\local-only\\source.mp4'); exit 7"));
        Assert.That(error.Message, Does.Contain("Test process failed").And.Not.Contain("local-only"));
    }

    [Test]
    public void MissingExecutableProducesUsefulInstallationError() =>
        Assert.That(async () => await runner.RunAsync(Path.Combine(root, "not-installed.exe"), [], "Missing tool", 10, CancellationToken.None),
            Throws.TypeOf<ProcessingException>().With.Message.Contains("Install the required tool"));

    [Test]
    public void ToolDeadlineInterruptsLongRunningProcess()
    {
        var elapsed = Stopwatch.StartNew();
        Assert.That(async () => await Run("Start-Sleep -Seconds 30", timeout: 1), Throws.TypeOf<ProcessingException>().With.Message.Contains("timed out"));
        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task CallerCancellationKillsTheOwnedRunningProcess()
    {
        var ready = Path.Combine(root, "started.pid");
        using var cancellation = new CancellationTokenSource();
        var marker = ready.Replace("'", "''");
        var task = Run($"[IO.File]::WriteAllText('{marker}.tmp', [string][Diagnostics.Process]::GetCurrentProcess().Id); [IO.File]::Move('{marker}.tmp', '{marker}'); Start-Sleep -Seconds 30", cancellation.Token);
        var deadline = Stopwatch.StartNew();
        while (!File.Exists(ready) && !task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        if (!File.Exists(ready))
        {
            cancellation.Cancel();
            try { await task; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Assert.Fail("Owned tool never signalled startup.");
        }
        var pid = int.Parse(await File.ReadAllTextAsync(ready), System.Globalization.CultureInfo.InvariantCulture);
        cancellation.Cancel();
        Assert.That(async () => await task, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(() => Process.GetProcessById(pid), Throws.ArgumentException);
    }

    private Task<string> Run(string command, CancellationToken token = default, int timeout = 10, int outputLimit = 1048576) =>
        runner.RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", command], "Test process", timeout, token, maxOutputChars: outputLimit);
}