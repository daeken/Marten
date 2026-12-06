using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Marten.Tools;

internal record WebPage(Uri Url, string Title, string Text, IReadOnlyList<WebPageLink> Links);
internal record WebPageLink(string Label, Uri Url);
internal sealed class WebPageReadException(string message) : Exception(message);

internal sealed class WebPageReader(HttpMessageHandler? testTransport = null)
{
    internal const int MaxBodyBytes = 1_048_576;
    internal const int MaxTextChars = 24_000;
    internal const int MaxLinks = 32;
    private const int MaxUrlChars = 2048;
    private const int MaxRedirects = 5;
    private const int MaxLabelChars = 160;
    private const int MaxTitleChars = 256;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    public async Task<WebPage> Fetch(Uri uri, CancellationToken ct, Uri? requiredOrigin = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(FetchTimeout);
        var token = budget.Token;
        try
        {
            ValidateUri(uri);
            if (requiredOrigin is not null) ValidateUri(requiredOrigin);
            uri = WithoutFragment(uri);
            var visited = new HashSet<Uri>();
            for (var hop = 0; ; hop++)
            {
                token.ThrowIfCancellationRequested();
                if (requiredOrigin is not null && (uri.Port != requiredOrigin.Port
                    || !uri.Scheme.Equals(requiredOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
                    || !uri.IdnHost.Equals(requiredOrigin.IdnHost, StringComparison.OrdinalIgnoreCase)))
                    throw new WebPageReadException("The page is outside the permitted origin.");
                if (!visited.Add(uri))
                    throw new WebPageReadException("The page has a redirect loop.");

                // A fresh handler per hop leaves no pooled connection that could skip vetting.
                using var client = testTransport is null ? new HttpClient(CreateHandler()) : new HttpClient(testTransport, false);
                client.Timeout = Timeout.InfiniteTimeSpan;
                using var request = new HttpRequestMessage(HttpMethod.Get, uri)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                };
                request.Headers.ConnectionClose = true;
                request.Headers.UserAgent.ParseAdd("Marten-WebPageReader/1.0");
                request.Headers.Accept.ParseAdd("text/html, text/plain;q=0.9");
                request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (hop >= MaxRedirects)
                        throw new WebPageReadException("The page redirected too many times.");
                    if (!response.Headers.NonValidated.TryGetValues("Location", out var locations)
                        || locations.Count != 1 || !TryResolve(uri, locations.First(), out var next))
                        throw new WebPageReadException("The page returned an invalid redirect.");
                    ValidateUri(next);
                    uri = WithoutFragment(next);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new WebPageReadException($"The page returned HTTP status {(int)response.StatusCode}.");

                var type = response.Content.Headers.ContentType;
                var isHtml = string.Equals(type?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
                if (!isHtml && !string.Equals(type?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
                    throw new WebPageReadException("The page did not return HTML or plain text.");
                if (type?.CharSet?.Trim('"') is { Length: > 0 } charset
                    && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                    && !charset.Equals("us-ascii", StringComparison.OrdinalIgnoreCase))
                    throw new WebPageReadException("The page uses an unsupported character encoding.");

                var body = await ReadBody(response.Content, token);
                var page = isHtml ? ReadHtml(uri, body, token) : ReadPlainText(uri, body, token);
                token.ThrowIfCancellationRequested();
                return page;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException)
        {
            throw new WebPageReadException("The page fetch timed out.");
        }
        catch (HttpRequestException e) when (e.InnerException is WebPageReadException blocked)
        {
            throw new WebPageReadException(blocked.Message);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or SocketException
            or FormatException or InvalidOperationException or ArgumentException or System.Security.Authentication.AuthenticationException)
        {
            // Network/content exception strings can include addresses, URLs, or untrusted response data.
            throw new WebPageReadException("The page could not be read.");
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0,
        SslOptions = new SslClientAuthenticationOptions
        {
            // Do not let certificate AIA/revocation URLs initiate independent network requests.
            CertificateChainPolicy = new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
        },
        ConnectCallback = ConnectPublic,
    };

    private static async ValueTask<Stream> ConnectPublic(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var uri = context.InitialRequestMessage.RequestUri!;
        var host = ValidateUri(uri);
        if (context.DnsEndPoint.Port != uri.Port)
            throw new WebPageReadException("The page endpoint is not allowed.");

        var addresses = await ResolvePublicAddresses(host, async (name, token) => await Dns.GetHostAddressesAsync(name, token), ct);
        // Also exclude globally numbered addresses assigned to this machine.
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => NormalizeAddress(u.Address)).ToHashSet();
        if (addresses.Any(local.Contains))
            throw new WebPageReadException("The page endpoint is not public.");

        foreach (var ip in addresses)
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // The original HTTP authority/SNI and normal TLS validation are retained by the handler.
                // This overload uses exactly the already-vetted address; it cannot resolve the hostname again.
                await socket.ConnectAsync(new IPEndPoint(ip, uri.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) when (!ct.IsCancellationRequested) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new WebPageReadException("The page could not be reached.");
    }

    internal static async Task<IPAddress[]> ResolvePublicAddresses(string host,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        // A trailing dot prevents DNS search suffixes from turning a public-looking host into a local name.
        var addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await resolve(host + ".", ct);
        if (addresses.Length is 0 or > 64 || addresses.Any(a => !IsPublicAddress(a)))
            throw new WebPageReadException("The page endpoint is not public.");
        return addresses.Select(NormalizeAddress).Distinct().ToArray();
    }

    internal static string ValidateUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http") || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || !ValidReference(uri.OriginalString) || uri.AbsoluteUri.Length > MaxUrlChars)
            throw new WebPageReadException("Use an HTTP or HTTPS URL on its default port, without credentials.");

        // Uri may hide empty userinfo, IPv6 zones, or escaped host characters after parsing.
        var raw = uri.OriginalString.AsSpan();
        var schemeEnd = raw.IndexOf(':');
        if (schemeEnd < 0 || !raw[(schemeEnd + 1)..].StartsWith("//", StringComparison.Ordinal))
            throw new WebPageReadException("The page URL is invalid.");
        var authority = raw[(schemeEnd + 3)..];
        var authorityEnd = authority.IndexOfAny('/', '?', '#');
        if (authorityEnd >= 0) authority = authority[..authorityEnd];
        if (authority.IsEmpty || authority.IndexOfAny('@', '%') >= 0)
            throw new WebPageReadException("The page URL authority is not allowed.");

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(uri.DnsSafeHost, out var address) || !IsPublicAddress(address))
                throw new WebPageReadException("The page endpoint is not public.");
            return address.ToString();
        }
        if (uri.HostNameType != UriHostNameType.Dns)
            throw new WebPageReadException("The page hostname is not public.");
        var host = uri.IdnHost.ToLowerInvariant();
        if (host.EndsWith('.')) host = host[..^1];
        var labels = host.Split('.');
        if (host.Length > 253 || labels.Length < 2 || labels.Any(l => l.Length is 0 or > 63
            || l[0] == '-' || l[^1] == '-' || l.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            || labels[^1].All(char.IsAsciiDigit)
            || labels[^1] is "localhost" or "local" or "localdomain" or "internal" or "home" or "lan" or "corp"
                or "onion" or "test" or "invalid" or "example" or "alt" or "arpa"
            || host == "ts.net" || host.EndsWith(".ts.net", StringComparison.Ordinal))
            throw new WebPageReadException("The page hostname is not public.");
        return host;
    }

    private static IPAddress NormalizeAddress(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    internal static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0) return false;
        Span<byte> b = stackalloc byte[16];
        if (!NormalizeAddress(ip).TryWriteBytes(b, out var length)) return false;
        if (length == 4)
        {
            return b[0] is > 0 and < 224 and not (10 or 127)
                && !(b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16) // Azure virtual platform IP.
                && !(b[0] == 100 && b[1] is >= 64 and <= 127) // Shared/tailnet range, including metadata.
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 172 && b[1] is >= 16 and <= 31)
                && !(b[0] == 192 && (b[1] == 168
                    || b[1] == 0 && b[2] is 0 or 2
                    || b[1] == 88 && b[2] == 99))
                && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        // Only global unicast, excluding protocol allocations, transition and documentation ranges.
        return length == 16 && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && (b[1] == 0x02 || b[1] == 0x01 && (b[2] <= 1 || b[2] == 0x0d && b[3] == 0xb8)))
            && !(b[0] == 0x3f && b[1] == 0xff && b[2] < 0x10);
    }

    private static bool ValidReference(string value) => value.Length is > 0 and <= MaxUrlChars
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\');

    private static bool TryResolve(Uri origin, string value, out Uri result)
    {
        result = null!;
        if (!ValidReference(value)) return false;
        var first = value.AsSpan();
        var firstDelimiter = first.IndexOfAny('/', '?', '#');
        if (firstDelimiter >= 0) first = first[..firstDelimiter];
        if (first.IndexOf(':') is var colon and >= 0)
        {
            if (!value.AsSpan(colon + 1).StartsWith("//", StringComparison.Ordinal)
                || !Uri.TryCreate(value, UriKind.Absolute, out var absolute)) return false;
            result = absolute;
            return true;
        }
        if (!Uri.TryCreate(origin, value, out var resolved)) return false;
        // Reject suspicious authorities before any normalization by relative URI resolution.
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            var raw = value.AsSpan(2);
            var end = raw.IndexOfAny('/', '?', '#');
            if (end >= 0) raw = raw[..end];
            if (raw.IsEmpty || raw.IndexOfAny('@', '%') >= 0) return false;
        }
        result = resolved;
        return true;
    }

    private static Uri WithoutFragment(Uri uri) => uri.Fragment.Length == 0 ? uri : new UriBuilder(uri) { Fragment = "" }.Uri;

    private static async Task<string> ReadBody(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxBodyBytes)
            throw new WebPageReadException("The page exceeds the response size limit.");
        var encodings = content.Headers.ContentEncoding;
        if (encodings.Count > 1) throw new WebPageReadException("The page uses an unsupported content encoding.");
        var encoding = encodings.FirstOrDefault()?.ToLowerInvariant();
        if (encoding is not (null or "identity" or "gzip" or "deflate" or "br"))
            throw new WebPageReadException("The page uses an unsupported content encoding.");

        using var wire = await content.ReadAsStreamAsync(ct);
        // Bound the wire and decoded content separately. Buffering the bounded wire first also
        // counts bytes a decoder might ignore (e.g. trailing data).
        using var raw = await ReadBounded(wire, ct);
        using Stream? decoder = encoding switch
        {
            "gzip" => new GZipStream(raw, CompressionMode.Decompress),
            "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
            "br" => new BrotliStream(raw, CompressionMode.Decompress),
            _ => null,
        };
        using var decoded = decoder is null ? null : await ReadBounded(decoder, ct);
        var bytes = decoded ?? raw;
        return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF');
    }

    private static async Task<MemoryStream> ReadBounded(Stream source, CancellationToken ct)
    {
        var result = new MemoryStream();
        try
        {
            var buffer = new byte[8192];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxBodyBytes + 1 - (int)result.Length)), ct);
                if (read == 0) break;
                if (result.Length + read > MaxBodyBytes)
                    throw new WebPageReadException("The page exceeds the response size limit.");
                result.Write(buffer, 0, read);
            }
            result.Position = 0;
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static WebPage ReadPlainText(Uri uri, string body, CancellationToken ct)
    {
        var text = new BoundedText(MaxTextChars);
        text.Add(body, preserveNewlines: true);
        ct.ThrowIfCancellationRequested();
        return new(uri, "", text.ToString(), []);
    }

    // Deliberately not a browser/DOM. Extract text and anchors from bounded HTML without
    // fetching subresources, honoring <base>, rendering CSS, or executing any markup.
    private static WebPage ReadHtml(Uri uri, string html, CancellationToken ct)
    {
        var title = new BoundedText(MaxTitleChars);
        var text = new BoundedText(MaxTextChars);
        var label = new BoundedText(MaxLabelChars);
        var links = new List<WebPageLink>();
        var seen = new HashSet<Uri>();
        var ignored = new Stack<string>();
        Uri? link = null;
        var inHead = false;

        void EndLink()
        {
            if (link is not null && seen.Add(link)) links.Add(new(label.ToString(), link));
            link = null;
            label.Clear();
        }

        for (var at = 0; at < html.Length;)
        {
            ct.ThrowIfCancellationRequested();
            if (html[at] != '<')
            {
                var next = html.IndexOf('<', at);
                if (next < 0) next = html.Length;
                if (!inHead && ignored.Count == 0)
                {
                    var value = WebUtility.HtmlDecode(html[at..next]);
                    text.Add(value);
                    if (link is not null) label.Add(value);
                }
                at = next;
                continue;
            }
            if (html.AsSpan(at).StartsWith("<!--", StringComparison.Ordinal))
            {
                var end = html.IndexOf("-->", at + 4, StringComparison.Ordinal);
                at = end < 0 ? html.Length : end + 3;
                continue;
            }
            if (at + 1 < html.Length && html[at + 1] is '!' or '?')
            {
                var end = html.IndexOf('>', at + 2);
                at = end < 0 ? html.Length : end + 1;
                continue;
            }
            var nameStart = at + 1;
            var closing = nameStart < html.Length && html[nameStart] == '/';
            if (closing) nameStart++;
            if (nameStart >= html.Length || !char.IsAsciiLetter(html[nameStart]))
            {
                if (!inHead && ignored.Count == 0)
                {
                    text.Add("<");
                    if (link is not null) label.Add("<");
                }
                at++;
                continue;
            }
            var nameEnd = nameStart;
            while (nameEnd < html.Length && !IsHtmlSpace(html[nameEnd]) && html[nameEnd] is not ('/' or '>')) nameEnd++;
            var name = nameEnd - nameStart <= 16 ? html[nameStart..nameEnd].ToLowerInvariant() : "";
            var captureHref = !closing && !inHead && ignored.Count == 0 && name == "a" && links.Count < MaxLinks;
            at = ReadAttributes(html, nameEnd, captureHref, out var href);

            if (!closing && name is "script" or "style" or "title" or "iframe" or "textarea" or "xmp" or "noembed" or "noframes" or "noscript")
            {
                var end = FindRawEnd(html, at, name);
                if (name == "title" && ignored.Count == 0 && title.Length == 0)
                    title.Add(WebUtility.HtmlDecode(html[at..end]));
                at = end;
                continue;
            }
            if (name is "template" or "svg" or "math" or "object")
            {
                if (closing)
                {
                    if (ignored.TryPeek(out var top) && name == top) ignored.Pop();
                }
                else
                {
                    if (ignored.Count >= 64) break;
                    ignored.Push(name);
                }
                continue;
            }
            if (ignored.Count != 0) continue;
            if (name == "head") inHead = !closing;
            if (name == "body" && !closing) inHead = false;
            if (inHead) continue;
            if (name == "a")
            {
                EndLink();
                if (!closing && links.Count < MaxLinks && href is not null && TryResolve(uri, href, out var candidate))
                {
                    try { ValidateUri(candidate); link = candidate; }
                    catch (WebPageReadException) { /* Nonpublic/unsupported link; do not surface it. */ }
                }
            }
            if (name is "p" or "br" or "hr" or "li" or "ul" or "ol" or "dt" or "dd" or "div" or "section"
                or "article" or "main" or "header" or "footer" or "nav" or "pre" or "blockquote" or "tr"
                or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                text.Break();
                label.Space();
            }
            else if (name is "td" or "th") { text.Space(); label.Space(); }
        }
        EndLink();
        return new(uri, title.ToString(), text.ToString(), links);
    }

    private static int FindRawEnd(string html, int at, string name)
    {
        var marker = "</" + name;
        while (at < html.Length)
        {
            var end = html.IndexOf(marker, at, StringComparison.OrdinalIgnoreCase);
            if (end < 0) break;
            at = end + marker.Length;
            if (at < html.Length && (IsHtmlSpace(html[at]) || html[at] is '>' or '/')) return end;
        }
        return html.Length;
    }

    private static bool IsHtmlSpace(char c) => c is ' ' or '\r' or '\n' or '\t' or '\f';

    private static int ReadAttributes(string html, int at, bool captureHref, out string? href)
    {
        href = null;
        while (at < html.Length)
        {
            if (html[at] == '>') return at + 1;
            if (IsHtmlSpace(html[at]) || html[at] == '/') { at++; continue; }
            var start = at++;
            while (at < html.Length && !IsHtmlSpace(html[at]) && html[at] is not ('=' or '>' or '/')) at++;
            var isHref = captureHref && href is null && html.AsSpan(start, at - start).Equals("href", StringComparison.OrdinalIgnoreCase);
            while (at < html.Length && IsHtmlSpace(html[at])) at++;
            if (at >= html.Length || html[at] != '=')
            {
                if (isHref) href = "";
                continue;
            }
            at++;
            while (at < html.Length && IsHtmlSpace(html[at])) at++;
            if (at >= html.Length) break;
            var quote = html[at] is '\'' or '"' ? html[at++] : '\0';
            var value = at;
            while (at < html.Length && (quote != '\0' ? html[at] != quote : !IsHtmlSpace(html[at]) && html[at] != '>')) at++;
            if (isHref) href = at - value > MaxUrlChars ? "" : WebUtility.HtmlDecode(html[value..at]).Trim();
            if (quote != '\0' && at < html.Length) at++;
        }
        href = null; // A tag without its closing delimiter is not an anchor.
        return html.Length;
    }

    private sealed class BoundedText(int limit)
    {
        private readonly StringBuilder _value = new();
        private char _separator;
        public int Length => _value.Length;
        public void Clear() { _value.Clear(); _separator = '\0'; }
        public void Break() => _separator = '\n';
        public void Space() { if (_separator == '\0') _separator = ' '; }
        public void Add(string value, bool preserveNewlines = false)
        {
            foreach (var rune in value.EnumerateRunes())
            {
                if (_value.Length >= limit) break;
                if (Rune.IsWhiteSpace(rune))
                {
                    if (preserveNewlines && rune.Value is '\r' or '\n') Break();
                    else Space();
                    continue;
                }
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
                var needsSeparator = _separator != '\0' && _value.Length != 0;
                if (_value.Length + (needsSeparator ? 1 : 0) + rune.Utf16SequenceLength > limit) break;
                if (needsSeparator) _value.Append(_separator);
                _separator = '\0';
                if (rune.IsBmp) _value.Append((char)rune.Value);
                else _value.Append(rune.ToString());
            }
        }
        public override string ToString() => _value.ToString();
    }
}
