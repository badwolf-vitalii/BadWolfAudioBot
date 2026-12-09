using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BadWolfAudioBot.Spotify;

internal sealed record AuthorizationGrant(string Code, string Verifier);

internal static class SpotifyOAuth
{
    internal const string RedirectUri = "http://127.0.0.1:8765/callback";
    internal const string Scopes = "user-read-playback-state user-modify-playback-state playlist-read-private playlist-modify-private playlist-modify-public user-library-read user-library-modify";

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string CreateChallenge(string verifier) =>
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    internal static string BuildAuthorizeUrl(string clientId, string verifier, string state) =>
        "https://accounts.spotify.com/authorize?" + Query(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri, ["scope"] = Scopes, ["state"] = state,
            ["show_dialog"] = "true",
            ["code_challenge_method"] = "S256", ["code_challenge"] = CreateChallenge(verifier)
        });

    internal static string Query(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Join("&", parameters.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));

    internal static Dictionary<string, string>? ParseCallback(string requestLine, string expectedState)
    {
        string[] fields = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 3 || fields[0] != "GET" || !fields[1].StartsWith("/callback?", StringComparison.Ordinal))
            return null;
        if (!Uri.TryCreate("http://127.0.0.1:8765" + fields[1], UriKind.Absolute, out var uri) ||
            uri.AbsolutePath != "/callback") return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = part.IndexOf('=');
            if (separator <= 0) return null;
            if (!values.TryAdd(WebUtility.UrlDecode(part[..separator]), WebUtility.UrlDecode(part[(separator + 1)..])))
                return null;
        }
        if (!values.TryGetValue("state", out var state) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(expectedState)))
            return null;
        return values;
    }

    // Bind only to IPv4 loopback; a regular Windows user need not reserve an HTTP.sys URL.
    internal static async Task<AuthorizationGrant> AuthorizeAsync(string clientId, CancellationToken cancellation)
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string state = Base64Url(RandomNumberGenerator.GetBytes(32));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var listener = new TcpListener(IPAddress.Loopback, 8765);
        try { listener.Start(); }
        catch (SocketException)
        {
            throw new SpotifyException("Cannot listen on 127.0.0.1:8765. Close the other app using that port and try again.");
        }
        try
        {
            OpenBrowser(BuildAuthorizeUrl(clientId, verifier, state));
            while (true)
            {
                using TcpClient peer = await listener.AcceptTcpClientAsync(timeout.Token);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var stream = peer.GetStream();
                Dictionary<string, string>? values;
                try
                {
                    string line = await ReadRequestLineAsync(stream, requestTimeout.Token);
                    values = ParseCallback(line, state);
                    bool accepted = values is not null;
                    await RespondAsync(stream, accepted, requestTimeout.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException ||
                    (ex is OperationCanceledException && !timeout.IsCancellationRequested))
                {
                    continue;
                }
                if (values is null) continue;
                if (values.ContainsKey("error"))
                    throw new SpotifyException("Spotify authorization was declined or failed.");
                if (!values.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                    throw new SpotifyException("Spotify did not return an authorization code.");
                return new AuthorizationGrant(code, verifier);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new SpotifyException("Spotify authorization timed out. Connect again.");
        }
        finally { listener.Stop(); }
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int used = 0;
        while (used < buffer.Length)
        {
            int received = await stream.ReadAsync(buffer.AsMemory(used), ct);
            if (received == 0) break;
            used += received;
            // Drain the complete HTTP headers before responding, within the bounded buffer.
            string headers = Encoding.ASCII.GetString(buffer, 0, used);
            if (headers.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int newline = headers.IndexOf("\r\n", StringComparison.Ordinal);
                return newline > 0 ? headers[..newline] : "";
            }
        }
        return "";
    }

    private static async Task RespondAsync(NetworkStream stream, bool accepted, CancellationToken ct)
    {
        string message = accepted
            ? "Authorization response received. Return to BadWolfAudioBot."
            : "Invalid authorization callback.";
        string body = "<!doctype html><meta charset=\"utf-8\"><title>BadWolfAudioBot</title><p>" + message + "</p>";
        byte[] content = Encoding.UTF8.GetBytes(body);
        string status = accepted ? "200 OK" : "400 Bad Request";
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {content.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(content, ct);
    }

    internal static void OpenBrowser(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
