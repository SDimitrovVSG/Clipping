using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Clipping;

public static class YouTubeNetwork
{
    private static bool Domain(string host, string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    public static bool IsMetadataHost(string host) => Domain(host, "youtube.com") || Domain(host, "googlevideo.com")
        || Domain(host, "ytimg.com") || host.Equals("youtubei.googleapis.com", StringComparison.OrdinalIgnoreCase);
    public static bool IsMediaUrl(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && Domain(uri.Host, "googlevideo.com") && uri.AbsolutePath == "/videoplayback";

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return b[0] is not (0 or 10 or 127) && b[0] < 224
                && !(b[0] == 100 && b[1] is >= 64 and <= 127)
                && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31)
                && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2))
                && !(b[0] == 192 && b[1] == 88 && b[2] == 99)
                && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8))
            && !(b[0] == 0x3f && b[1] == 0xff && b[2] < 0x10);
    }

    public static async Task<Stream> ConnectPublicAsync(string host, int port, CancellationToken token)
    {
        if (port != 443 || !IsMetadataHost(host)) throw new ProcessingException("Blocked non-YouTube outbound connection.");
        var addresses = await Dns.GetHostAddressesAsync(host, token);
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublicAddress(ip)))
            throw new ProcessingException("Blocked a non-public YouTube network destination.");
        SocketException? failure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex) { socket.Dispose(); failure = ex; }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Unable to connect to YouTube.", failure);
    }

    public static SocketsHttpHandler MediaHandler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        ConnectCallback = (context, token) => new ValueTask<Stream>(ConnectPublicAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token))
    };
}

// yt-dlp's metadata traffic also passes through an allowlisted, DNS-pinned HTTPS tunnel.
public sealed class YouTubeMetadataProxy : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping;
    private readonly ILogger logger;
    private readonly List<Task> connections = new();
    private readonly string authorization;
    private readonly Task accepting;
    public string Address { get; }

    public YouTubeMetadataProxy(ILogger logger, CancellationToken token)
    {
        this.logger = logger;
        stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        authorization = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("local:" + password));
        listener.Start();
        Address = $"http://local:{password}@127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        accepting = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token);
                connections.RemoveAll(t => t.IsCompleted);
                if (connections.Count >= 16)
                {
                    client.Dispose();
                    logger.LogWarning("YouTube metadata connection limit reached");
                    continue;
                }
                connections.Add(TunnelAsync(client));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (SocketException) when (stopping.IsCancellationRequested) { }
    }

    private async Task TunnelAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await using var local = client.GetStream();
                var header = new List<byte>();
                var one = new byte[1];
                while (header.Count < 8192)
                {
                    if (await local.ReadAsync(one, timeout.Token) == 0) throw new IOException("Incomplete proxy request.");
                    header.Add(one[0]);
                    if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                }
                var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
                var parts = lines[0].Split(' ');
                if (header.Count >= 8192 || parts.Length != 3 || parts[0] != "CONNECT"
                    || !lines.Any(l => l.Equals("Proxy-Authorization: " + authorization, StringComparison.OrdinalIgnoreCase))
                    || !Uri.TryCreate("https://" + parts[1], UriKind.Absolute, out var destination)
                    || destination.Port != 443 || destination.AbsolutePath != "/" || destination.UserInfo.Length != 0
                    || !YouTubeNetwork.IsMetadataHost(destination.Host))
                {
                    logger.LogWarning("Blocked invalid or unapproved YouTube metadata proxy request");
                    await local.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
                    return;
                }
                await using var remote = await YouTubeNetwork.ConnectPublicAsync(destination.Host, destination.Port, timeout.Token);
                await local.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), timeout.Token);
                var upload = local.CopyToAsync(remote, timeout.Token);
                var download = remote.CopyToAsync(local, timeout.Token);
                await Task.WhenAny(upload, download);
                await timeout.CancelAsync();
                try { await Task.WhenAll(upload, download); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                logger.LogDebug("YouTube metadata tunnel cancelled or timed out");
            }
            catch (Exception ex) when (ex is IOException or SocketException or ProcessingException or HttpRequestException)
            {
                logger.LogWarning(ex, "YouTube metadata tunnel failed");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        await accepting;
        await Task.WhenAll(connections);
        stopping.Dispose();
    }
}