using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed record ToolProbe(bool Available, string Message);

public interface IProcessRunner
{
    Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation,
        int timeoutSeconds, CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576);
}

public sealed class ProcessRunner(IOptions<LocalOptions> options, IWebHostEnvironment environment,
    ILogger<ProcessRunner> logger) : IProcessRunner
{
    public async Task<ToolProbe> ProbeAsync(string executable, string argument, CancellationToken token)
    {
        try
        {
            await RunAsync(executable, [argument], "Dependency check", options.Value.ToolTimeoutSeconds, token);
            return new(true, "Installed and executable.");
        }
        catch (ProcessingException ex)
        {
            logger.LogWarning(ex, "Dependency check failed for {Tool}", executable);
            return new(false, "Tool unavailable or check failed. Verify its executable path and installation.");
        }
    }

    public async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string operation,
        int timeoutSeconds, CancellationToken token, string? workingDirectory = null, int maxOutputChars = 1048576)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var path = executable.Contains('\\') || executable.Contains('/')
            ? Path.GetFullPath(executable, environment.ContentRootPath) : executable;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = path, UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = workingDirectory ?? environment.ContentRootPath,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        var started = false;
        Task? draining = null;
        try
        {
            started = process.Start();
            if (!started) throw new InvalidOperationException("Tool process did not start.");
            process.StandardInput.Close();
            var stdout = ReadBoundedAsync(process.StandardOutput, maxOutputChars, timeout.Token);
            var stderr = ReadBoundedAsync(process.StandardError, 16384, timeout.Token);
            draining = Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync(timeout.Token);
            await draining;
            if (process.ExitCode != 0)
            {
                logger.LogError("{Operation} exited with {Code}: {Diagnostics}", operation, process.ExitCode, stderr.Result.Text);
                throw new ProcessingException($"{operation} failed. Check the local tool installation, input, and application log.");
            }
            if (stdout.Result.Truncated) throw new ProcessingException($"{operation} returned too much output.");
            return stdout.Result.Text;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ProcessingException($"{operation} timed out. Increase the configured timeout or use a smaller model/video.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            logger.LogError(ex, "Unable to execute {Operation} with {Tool}", operation, executable);
            throw new ProcessingException($"{operation} could not run. Install the required tool and verify its configured path.", ex);
        }
        finally
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            if (draining is not null)
            {
                try { await draining; }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    logger.LogDebug("Output reading cancelled for {Operation}", operation);
                }
            }
        }
    }
    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var text = new StringBuilder();
        var truncated = false;
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            var remaining = limit - text.Length;
            text.Append(buffer, 0, Math.Min(read, remaining));
            truncated |= read > remaining;
        }
        return (text.ToString(), truncated);
    }
}
