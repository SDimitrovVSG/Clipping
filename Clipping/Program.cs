using System.Net;
using Clipping;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5010");
builder.Services.AddOptions<LocalOptions>().BindConfiguration("Local")
    .Validate(o => o.MaxUploadBytes is > 0 and <= 2L * 1024 * 1024 * 1024
        && o.MaxJobs is > 0 and <= 1000 && o.RetentionHours is >= 1 and <= 168
        && o.ToolTimeoutSeconds is >= 1 and <= 60
        && InputValidation.IsLocalServer(o.OllamaAddress)
        && o.WhisperModels.Count > 0 && o.WhisperModels.ContainsKey(o.DefaultWhisperModel)
        && InputValidation.IsModelName(o.OllamaModel)
        && o.MaxVideoDurationSeconds is >= 1 and <= 14400
        && o.ProcessTimeoutSeconds is >= 1 and <= 86400
        && o.DownloadTimeoutSeconds is >= 1 and <= 7200
        && o.TranscriptionChunkSeconds is >= 10 and <= 1800
        && o.ChunkOverlapSeconds >= 0 && o.ChunkOverlapSeconds <= 10 && o.ChunkOverlapSeconds * 2 < o.TranscriptionChunkSeconds
        && o.WhisperThreads is >= 1 and <= 64
        && (o.WhisperLanguage == "auto" || System.Text.RegularExpressions.Regex.IsMatch(o.WhisperLanguage, @"\A[a-z]{2,3}\z"))
        && o.OllamaTimeoutSeconds is >= 1 and <= 7200
        && o.SelectionWindowCharacters is >= 4000 and <= 32000
        && o.OllamaContextSize is >= 8192 and <= 32768
        && o.OllamaOutputTokens is >= 1024 and <= 8192 && o.OllamaOutputTokens < o.OllamaContextSize
        && o.ClipSelection.IsValid
        && o.RenderThreads is >= 1 and <= 64
        && !string.IsNullOrWhiteSpace(o.StorageDirectory), "Invalid Local configuration.")
    .ValidateOnStart();
var uploadLimit = builder.Configuration.GetValue<long?>("Local:MaxUploadBytes") ?? 536870912;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = uploadLimit + 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = uploadLimit);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<JobStorage>();
builder.Services.AddSingleton<ProcessRunner>();
builder.Services.AddSingleton<IProcessRunner>(sp => sp.GetRequiredService<ProcessRunner>());
builder.Services.AddSingleton<DependencyChecker>();
builder.Services.AddSingleton<VideoService>();
builder.Services.AddSingleton<YouTubeDownloader>();
builder.Services.AddSingleton<ITranscriptionService, WhisperCppTranscriptionService>();
builder.Services.AddSingleton<OllamaClient>();
builder.Services.AddSingleton<IClipSelectionService, OllamaClipSelectionService>();
builder.Services.AddSingleton<IVideoGenerationService, FFmpegVideoGenerationService>();
builder.Services.AddSingleton<ClipExportService>();
builder.Services.AddRateLimiter(options =>
{
    options.AddConcurrencyLimiter("saved-restoration", limiter =>
    {
        limiter.PermitLimit = 2;
        limiter.QueueLimit = 0;
    });
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SavedRestore")
            .LogWarning("Saved restoration capacity reached");
        await Results.Problem("Two saved restorations are already running. Retry shortly.", statusCode: 429)
            .ExecuteAsync(context.HttpContext);
    };
});
builder.Services.AddHostedService<FoundationWorker>();
builder.Services.AddHttpClient("ollama", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(OllamaClient.CreateHandler);
builder.Services.AddHttpClient("youtube-media", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(YouTubeNetwork.MediaHandler);

var app = builder.Build();
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    var host = context.Request.Host.Host;
    if (remote is null || !IPAddress.IsLoopback(remote)
        || !(host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)))
    {
        await Results.Problem("This application accepts local requests only.", statusCode: 403).ExecuteAsync(context);
        return;
    }
    if (context.Request.Headers.TryGetValue("Origin", out var origin)
        && (!Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri)
            || uri.Authority != context.Request.Host.Value || uri.Scheme != context.Request.Scheme))
    {
        await Results.Problem("Cross-origin requests are not allowed.", statusCode: 403).ExecuteAsync(context);
        return;
    }
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; media-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'";
    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogInformation("Request cancelled: {TraceId}", context.TraceIdentifier);
    }
    catch (BadHttpRequestException ex)
    {
        app.Logger.LogWarning(ex, "Invalid HTTP request {TraceId}", context.TraceIdentifier);
        if (!context.Response.HasStarted)
            await Results.Problem("Invalid request or upload exceeds the configured limit.", statusCode: ex.StatusCode).ExecuteAsync(context);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Request failed: {TraceId}", context.TraceIdentifier);
        if (!context.Response.HasStarted)
            await Results.Problem("The operation failed. Check the application log for details.", statusCode: 500).ExecuteAsync(context);
        else
            context.Abort();
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.MapFoundationEndpoints();
app.Run();

public partial class Program;
