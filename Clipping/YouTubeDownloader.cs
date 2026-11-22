using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Clipping;

public sealed record YouTubeMedia(Uri Video, Uri? Audio, double DurationSeconds, string? UserAgent);

public sealed class YouTubeDownloader(IProcessRunner runner, IOptions<LocalOptions> settings,
    IWebHostEnvironment environment,
    IHttpClientFactory clients,
    ILogger<YouTubeDownloader> logger)
{
    public static string[] MetadataArguments(string url, string proxy, string deno) =>
        ["--ignore-config", "--no-plugin-dirs", "--no-playlist", "--use-extractors", "youtube", "--skip-download",
         "--dump-single-json", "--no-progress", "--no-warnings", "--no-cache-dir", "--socket-timeout", "30",
         "--retries", "1", "--extractor-retries", "1", "--proxy", proxy,
         "--no-js-runtimes", "--js-runtimes", "deno:" + deno,
         "--format", "bv[protocol=https]+ba[protocol=https]/b[protocol=https]", "--", url];

    public static YouTubeMedia ParseMetadata(string json, string videoId, int maxDuration)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("id").GetString() != videoId || root.GetProperty("extractor_key").GetString() != "Youtube")
                throw new ProcessingException("YouTube returned metadata for an unexpected video.");
            if (root.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True
                || root.TryGetProperty("live_status", out var liveStatus) && liveStatus.GetString() is "is_live" or "is_upcoming"
                || root.TryGetProperty("has_drm", out var drm) && drm.ValueKind == JsonValueKind.True
                || !root.TryGetProperty("availability", out var availability) || availability.GetString() is not ("public" or "unlisted"))
                throw new ProcessingException("Only public/unlisted, non-DRM, finished YouTube videos are supported. Restricted or live videos are not downloaded.");
            var duration = root.GetProperty("duration").GetDouble();
            if (!double.IsFinite(duration) || duration <= 0 || duration > maxDuration)
                throw new ProcessingException($"YouTube video exceeds the configured duration limit ({maxDuration} seconds).");
            string? userAgent = null;
            if (root.TryGetProperty("http_headers", out var headers) && headers.TryGetProperty("User-Agent", out var agent))
            {
                userAgent = agent.GetString();
                if (string.IsNullOrWhiteSpace(userAgent) || userAgent.Length > 1024 || userAgent.Any(char.IsControl))
                    throw new ProcessingException("YouTube returned an invalid media user agent.");
            }
            Uri Media(JsonElement format)
            {
                if (format.TryGetProperty("has_drm", out var protectedFormat) && protectedFormat.ValueKind == JsonValueKind.True
                    || !Uri.TryCreate(format.GetProperty("url").GetString(), UriKind.Absolute, out var uri)
                    || !YouTubeNetwork.IsMediaUrl(uri))
                    throw new ProcessingException("YouTube did not provide an approved direct HTTPS media URL. Check yt-dlp and its JavaScript runtime.");
                return uri;
            }
            if (root.TryGetProperty("requested_formats", out var formats))
            {
                if (formats.GetArrayLength() != 2) throw new ProcessingException("Unsupported YouTube stream selection.");
                return new(Media(formats[0]), Media(formats[1]), duration, userAgent);
            }
            return new(Media(root), null, duration, userAgent);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ProcessingException("yt-dlp returned invalid video metadata. Update yt-dlp and install its supported JavaScript runtime.", ex);
        }
    }

    public async Task<string> DownloadAsync(string normalizedUrl, string jobDirectory, string work, CancellationToken token)
    {
        var url = InputValidation.NormalizeYouTubeUrl(normalizedUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.Value.DownloadTimeoutSeconds));
        try
        {
            await using var proxy = new YouTubeMetadataProxy(logger, timeout.Token);
            var configuredDeno = settings.Value.DenoPath;
            var deno = configuredDeno.Contains('\\') || configuredDeno.Contains('/')
                ? Path.GetFullPath(configuredDeno, environment.ContentRootPath) : configuredDeno;
            var json = await runner.RunAsync(settings.Value.YtDlpPath, MetadataArguments(url, proxy.Address, deno),
                "YouTube metadata retrieval (yt-dlp)", settings.Value.DownloadTimeoutSeconds, timeout.Token, work, 16 * 1024 * 1024);
            var media = ParseMetadata(json, url[(url.LastIndexOf('=') + 1)..], settings.Value.MaxVideoDurationSeconds);
            using var client = clients.CreateClient("youtube-media");
            if (media.UserAgent is not null) client.DefaultRequestHeaders.Add("User-Agent", media.UserAgent);
            long total = 0;
            async Task<string> Download(Uri source, string fileName)
            {
                var target = Path.Combine(work, fileName);
                for (var attempt = 1; ; attempt++)
                {
                    var completed = false;
                    var created = false;
                    try
                    {
                        using var response = await GetMediaAsync(client, source, timeout.Token);
                        response.EnsureSuccessStatusCode();
                        var length = response.Content.Headers.ContentLength;
                        if (length > settings.Value.MaxUploadBytes - total)
                            throw new ProcessingException("YouTube source exceeds the configured video size limit.");
                        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                        created = true;
                        var buffer = new byte[81920];
                        long downloaded = 0;
                        while (true)
                        {
                            int read;
                            try { read = await input.ReadAsync(buffer, timeout.Token); }
                            catch (IOException ex) { throw new HttpRequestException("YouTube interrupted the media stream.", ex); }
                            if (read == 0) break;
                            downloaded += read;
                            if (downloaded > settings.Value.MaxUploadBytes - total)
                                throw new ProcessingException("YouTube source exceeds the configured video size limit.");
                            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                        }
                        if (length is { } expected && downloaded != expected)
                            throw new HttpRequestException("YouTube returned an incomplete media stream.");
                        if (downloaded == 0) throw new HttpRequestException("YouTube returned an empty media stream.");
                        await output.FlushAsync(timeout.Token);
                        total += downloaded;
                        completed = true;
                        return target;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is null)
                    {
                        logger.LogWarning(ex, "YouTube media transport failed for {Stream}, attempt {Attempt} of 3", fileName, attempt);
                        if (attempt >= 3)
                            throw new ProcessingException("YouTube repeatedly interrupted the media download after three attempts. Retry later, check your connection, or upload an authorized local copy.", ex);
                    }
                    finally
                    {
                        if (created && !completed) File.Delete(target);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt), timeout.Token);
                }
            }
            var video = await Download(media.Video, "video-stream");
            var audio = media.Audio is null ? null : await Download(media.Audio, "audio-stream");
            var source = Path.Combine(jobDirectory, "source.mkv");
            await runner.RunAsync(settings.Value.FFmpegPath, VideoCommands.Merge(video, audio, source),
                "YouTube stream merge (FFmpeg)", settings.Value.ProcessTimeoutSeconds, timeout.Token);
            if (!File.Exists(source) || new FileInfo(source).Length == 0 || new FileInfo(source).Length > settings.Value.MaxUploadBytes)
                throw new ProcessingException("YouTube stream merge produced an empty or oversized source.");
            return source;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ProcessingException("YouTube download timed out. Try a shorter video or increase DownloadTimeoutSeconds.");
        }
        catch (HttpRequestException ex)
        {
            throw new ProcessingException("YouTube media download failed. The public stream may have expired or access may be restricted. No access restrictions will be bypassed.", ex);
        }
    }

    private async Task<HttpResponseMessage> GetMediaAsync(HttpClient client, Uri source, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            if (!YouTubeNetwork.IsMediaUrl(source))
                throw new ProcessingException("Blocked an unapproved YouTube media destination.");
            var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            using (response)
            {
                if (redirects >= 3)
                    throw new ProcessingException("YouTube media exceeded the three-redirect limit. Retry later or upload an authorized local copy.");
                var location = response.Headers.Location;
                if (location is null || !Uri.TryCreate(source, location, out var destination) || !YouTubeNetwork.IsMediaUrl(destination))
                    throw new ProcessingException("Blocked a missing or unapproved YouTube media redirect. Only HTTPS googlevideo.com playback URLs are allowed.");
                logger.LogInformation("Following approved YouTube media redirect {Redirect} (HTTP {Status})", redirects + 1, (int)response.StatusCode);
                source = destination;
            }
        }
    }
}