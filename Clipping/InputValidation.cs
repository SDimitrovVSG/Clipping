using System.Net;
using System.Text.RegularExpressions;

namespace Clipping;

public static partial class InputValidation
{
    public static bool IsLocalServer(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == "http" && uri.UserInfo.Length == 0
        && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    public static bool IsModelName(string name) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= 100 && ModelName().IsMatch(name)
        && !name.Contains("cloud", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeYouTubeUrl(string value)
    {
        if (value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new ArgumentException("Use a public HTTPS YouTube video URL.");
        string? id = null;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
            id = uri.AbsolutePath.Trim('/');
        else if (uri.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com")
        {
            if (uri.AbsolutePath == "/watch")
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                if (query.TryGetValue("v", out var values) && values.Count == 1)
                    id = values[0];
            }
            else if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal)
                || uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal))
                id = uri.AbsolutePath.Split('/').Last();
        }
        if (id is null || !VideoId().IsMatch(id))
            throw new ArgumentException("Use a YouTube watch, Shorts, live, or youtu.be URL with a valid video ID.");
        return $"https://www.youtube.com/watch?v={id}";
    }

    public static string ValidateFileName(string fileName, long length, long maxBytes)
    {
        if (length <= 0 || length > maxBytes)
            throw new ArgumentException($"Upload a non-empty video no larger than {maxBytes / 1024 / 1024} MiB.");
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension is not (".mp4" or ".mov" or ".mkv" or ".webm" or ".avi"))
            throw new ArgumentException("Supported files: MP4, MOV, MKV, WebM, AVI.");
        return extension;
    }

    public static bool HasVideoSignature(ReadOnlySpan<byte> bytes, string extension) => extension switch
    {
        ".mp4" or ".mov" => bytes.Length >= 12 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8),
        ".mkv" or ".webm" => bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }),
        ".avi" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("AVI "u8),
        _ => false
    };

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoId();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.:/-]*\z")]
    private static partial Regex ModelName();
}