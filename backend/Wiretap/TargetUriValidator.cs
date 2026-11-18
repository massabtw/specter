using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// Options controlling outbound replay validation.
/// <paramref name="AllowLoopbackTarget"/> should ONLY be enabled for server-defaulted internal echo targets.
/// </summary>
public sealed record ReplayOptions(bool AllowLoopbackTarget = false);

internal static class TargetUriValidator
{
    public const int DefaultMaxResponseBytes = 4 * 1024 * 1024; // 4 MB

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"
    };

    private static readonly HashSet<string> HopByHopAndManagedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Content-Length",
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "Proxy-Connection",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
        "Expect"
    };

    public static SocketsHttpHandler CreateSafeSocketsHandler(bool allowLoopback = false)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                if (IsBlockedHostname(host, allowLoopback))
                {
                    throw new HttpRequestException($"Blocked target host '{host}' (SSRF policy).");
                }

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
                }

                if (addresses.Length == 0)
                {
                    throw new HttpRequestException($"Could not resolve target host '{host}'.");
                }

                var allowedAddresses = new List<IPAddress>(addresses.Length);
                foreach (var addr in addresses)
                {
                    if (IsBlockedIpAddress(addr, allowLoopback))
                    {
                        throw new HttpRequestException($"Target host '{host}' resolved to blocked IP '{addr}'.");
                    }
                    allowedAddresses.Add(addr);
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                try
                {
                    await socket.ConnectAsync(allowedAddresses.ToArray(), context.DnsEndPoint.Port, cancellationToken)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public static Uri ValidateHttpTargetUri(string rawUrl, bool allowLoopback = false)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new ArgumentException("Target URL cannot be empty.", nameof(rawUrl));
        }

        if (ContainsControlChars(rawUrl))
        {
            throw new ArgumentException("Target URL contains invalid control characters.", nameof(rawUrl));
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"Invalid target URL '{rawUrl}'.", nameof(rawUrl));
        }

        return ValidateParsedHttpUri(uri, allowLoopback);
    }

    public static Uri ValidateParsedHttpUri(Uri uri, bool allowLoopback = false)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported URI scheme '{uri.Scheme}'. Only http and https are allowed.", nameof(uri));
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("Target URI must specify a valid host.", nameof(uri));
        }

        var host = uri.DnsSafeHost;
        if (IsBlockedHostname(host, allowLoopback))
        {
            throw new ArgumentException($"Target host '{host}' is blocked by SSRF policy.", nameof(uri));
        }

        if (IPAddress.TryParse(host, out var ip) && IsBlockedIpAddress(ip, allowLoopback))
        {
            throw new ArgumentException($"Target IP address '{ip}' is blocked by SSRF policy.", nameof(uri));
        }

        return uri;
    }

    public static Uri CombineTargetUri(Uri baseUri, string? cassettePathAndQuery, bool allowLoopback = false)
    {
        ValidateParsedHttpUri(baseUri, allowLoopback);

        if (string.IsNullOrEmpty(baseUri.AbsolutePath) || baseUri.AbsolutePath == "/")
        {
            var rawRel = cassettePathAndQuery ?? "/";
            if (ContainsControlChars(rawRel))
            {
                throw new ArgumentException("Cassette pathAndQuery contains invalid control characters.", nameof(cassettePathAndQuery));
            }

            var normalizedRel = "/" + rawRel.Trim().TrimStart('/');
            var combined = new Uri(baseUri, normalizedRel);

            if (Uri.Compare(combined, baseUri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new ArgumentException("Cassette pathAndQuery attempted to alter the target host or scheme.", nameof(cassettePathAndQuery));
            }

            return ValidateParsedHttpUri(combined, allowLoopback);
        }

        return baseUri;
    }

    public static bool IsBlockedHostname(string host, bool allowLoopback = false)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (!allowLoopback && (h == "localhost" || h.EndsWith(".localhost", StringComparison.Ordinal)))
        {
            return true;
        }

        if (h == "metadata.google.internal" ||
            h.EndsWith(".local", StringComparison.Ordinal) ||
            h.EndsWith(".internal", StringComparison.Ordinal) ||
            h.EndsWith(".localdomain", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    public static bool IsBlockedIpAddress(IPAddress address, bool allowLoopback = false)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return !allowLoopback;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var b0 = bytes[0];
            var b1 = bytes[1];
            var b2 = bytes[2];

            if (b0 == 0) return true; // 0.0.0.0/8
            if (b0 == 10) return true; // 10.0.0.0/8 (RFC1918)
            if (b0 == 100 && (b1 & 0xC0) == 64) return true; // 100.64.0.0/10 (CGNAT)
            if (b0 == 127) return !allowLoopback; // 127.0.0.0/8 (Loopback)
            if (b0 == 169 && b1 == 254) return true; // 169.254.0.0/16 (Link-local / Cloud Metadata)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return true; // 172.16.0.0/12 (RFC1918)
            if (b0 == 192 && b1 == 0 && b2 == 0) return true; // 192.0.0.0/24
            if (b0 == 192 && b1 == 168) return true; // 192.168.0.0/16 (RFC1918)
            if (b0 == 198 && (b1 == 18 || b1 == 19)) return true; // 198.18.0.0/15 (Benchmarking)
            if (b0 >= 224) return true; // Multicast / Reserved / Broadcast
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None))
            {
                return true;
            }

            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = address.GetAddressBytes();
            // ULA fc00::/7
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }

            // Well-known NAT64 prefix 64:ff9b::/96 -> inspect embedded IPv4
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                var embeddedV4 = new IPAddress(bytes[12..16]);
                return IsBlockedIpAddress(embeddedV4, allowLoopback);
            }
        }

        return false;
    }

    public static HttpMethod ValidateAndParseHttpMethod(string? rawMethod)
    {
        var method = string.IsNullOrWhiteSpace(rawMethod) ? "GET" : rawMethod.Trim().ToUpperInvariant();
        if (!IsValidRfc9110Token(method) || !AllowedMethods.Contains(method))
        {
            throw new ArgumentException($"Invalid or unsupported HTTP method '{rawMethod}'.", nameof(rawMethod));
        }

        return new HttpMethod(method);
    }

    public static bool IsHopByHopOrManagedHeader(string name) => HopByHopAndManagedHeaders.Contains(name);

    public static bool IsValidRfc9110Token(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        foreach (var ch in token)
        {
            var isTchar =
                (ch >= '0' && ch <= '9') ||
                (ch >= 'A' && ch <= 'Z') ||
                (ch >= 'a' && ch <= 'z') ||
                ch is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!isTchar)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidHeaderValue(string value)
    {
        foreach (var ch in value)
        {
            if (ch == '\r' || ch == '\n' || ch == '\0' || ch == 0x7F || (ch < 0x20 && ch != '\t'))
            {
                return false;
            }
        }
        return true;
    }

    public static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch == '\r' || ch == '\n' || ch == '\0' || ch < 0x20 || ch == 0x7F)
            {
                return true;
            }
        }
        return false;
    }

    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes = DefaultMaxResponseBytes,
        CancellationToken ct = default)
    {
        if (content.Headers.ContentLength is { } cl && cl > maxBytes)
        {
            throw new InvalidOperationException($"Response body Content-Length ({cl} bytes) exceeds maximum allowed limit ({maxBytes} bytes).");
        }

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        var totalRead = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidOperationException($"Response body exceeds maximum allowed size of {maxBytes} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
