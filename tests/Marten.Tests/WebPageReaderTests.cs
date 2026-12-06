using System.IO.Compression;
using System.Net;
using System.Text;
using Marten.Tools;

namespace Marten.Tests;

public class WebPageReaderTests
{
    private static readonly Uri Start = new("https://example.org/docs/start");

    [Theory]
    [InlineData("ftp://example.org/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://example.org:80/")]
    [InlineData("http://example.org:443/")]
    [InlineData("https://username:password@example.org/")]
    [InlineData("https://@example.org/")]
    [InlineData("http://localhost/")]
    [InlineData("http://loop.LocaLHost./")]
    [InlineData("http://printer.local/")]
    [InlineData("http://private/")]
    [InlineData("http://name.home.arpa/")]
    [InlineData("http://metadata.google.internal/")]
    [InlineData("https://device.tailnet.ts.net./")]
    [InlineData("http://127.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f000001/")]
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[2606:4700::1111%25lo0]/")]
    public async Task RejectsUnsafeUrisBeforeTransport(string input)
    {
        using var fake = new Fake((_, _) => throw new InvalidOperationException("Unexpected fetch"));
        await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(new(input), default));
        Assert.Equal(0, fake.RequestCount);
    }

    [Theory]
    [InlineData("https://Example.ORG.:443/", "example.org")]
    [InlineData("http://bücher.de:80/", "xn--bcher-kva.de")]
    [InlineData("https://1.1.1.1/", "1.1.1.1")]
    [InlineData("https://[2606:4700::1111]/", "2606:4700::1111")]
    public void CanonicalizesAllowedEndpoints(string input, string host) =>
        Assert.Equal(host, WebPageReader.ValidateUri(new(input)));

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("100.100.100.200")]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.255.255")]
    [InlineData("192.0.0.192")]
    [InlineData("192.0.2.1")]
    [InlineData("198.19.0.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.0.1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd7a:115c:a1e0::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("2001::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::")]
    [InlineData("3fff:fff::1")]
    public void RejectsNonPublicAddresses(string input) => Assert.False(WebPageReader.IsPublicAddress(IPAddress.Parse(input)));

    [Fact]
    public async Task RejectsWholeDnsSetIfAnyAnswerIsUnacceptableAndDoesNotCache()
    {
        var runs = 0;
        using var cts = new CancellationTokenSource();
        Task<IPAddress[]> Resolve(string host, CancellationToken ct)
        {
            Assert.Equal("example.org.", host);
            Assert.Equal(cts.Token, ct);
            return Task.FromResult(++runs == 1
                ? new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("::ffff:1.1.1.1"), IPAddress.Parse("2606:4700::1111") }
                : new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("::ffff:127.0.0.1") });
        }
        Assert.Equal(new[] { "1.1.1.1", "2606:4700::1111" },
            (await WebPageReader.ResolvePublicAddresses("example.org", Resolve, cts.Token)).Select(a => a.ToString()));
        await Assert.ThrowsAsync<WebPageReadException>(() => WebPageReader.ResolvePublicAddresses("example.org", Resolve, cts.Token));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task DirectAddressNeverConsultsResolver()
    {
        var addresses = await WebPageReader.ResolvePublicAddresses("::ffff:1.1.1.1", (_, _) => throw new Exception(), default);
        Assert.Equal(IPAddress.Parse("1.1.1.1"), Assert.Single(addresses));
    }

    [Theory]
    [InlineData("http://169.254.169.254/private")]
    [InlineData("//127.1/private")]
    [InlineData("//user:pass@example.net/private")]
    [InlineData("//@example.net/private")]
    [InlineData("https://@example.net/private")]
    [InlineData("https:private")]
    [InlineData("https://example.net:444/private")]
    [InlineData("https://device.tailnet.ts.net/private")]
    public async Task RejectsRedirectBeforeTransportAndDoesNotExposeLocation(string target)
    {
        using var fake = new Fake((_, _) => Task.FromResult(Redirect(target)));
        var error = await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(Start, default));
        Assert.DoesNotContain("private", error.Message);
        Assert.DoesNotContain(target, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, fake.RequestCount);
    }

    [Fact]
    public async Task RevalidatesRelativeAndCrossOriginRedirectsWithoutCredentials()
    {
        var seen = new List<string>();
        using var fake = new Fake((r, _) =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal(HttpVersion.Version11, r.Version);
            Assert.True(r.Headers.ConnectionClose);
            Assert.Null(r.Headers.Authorization);
            Assert.Null(r.Headers.Referrer);
            Assert.False(r.Headers.Contains("Cookie"));
            Assert.False(r.Headers.Contains("Proxy-Authorization"));
            Assert.Null(r.Content);
            seen.Add(r.RequestUri!.AbsoluteUri);
            if (seen.Count == 1)
            {
                var redirect = Redirect("../landing#anchor");
                redirect.Headers.TryAddWithoutValidation("Set-Cookie", "id=private; Secure");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(seen.Count == 2 ? Redirect("//example.net/last") : Page("final", "text/plain"));
        });
        var page = await new WebPageReader(fake).Fetch(new(Start, "#start"), default);
        Assert.Equal(new[] { "https://example.org/docs/start", "https://example.org/landing", "https://example.net/last" }, seen);
        Assert.Equal(new Uri("https://example.net/last"), page.Url);
        Assert.Equal("final", page.Text);
    }

    [Theory]
    [InlineData("https://example.net/private")]
    [InlineData("http://example.org/private")]
    public async Task RequiredOriginRejectsInitialUrlBeforeTransport(string target)
    {
        using var fake = new Fake((_, _) => throw new InvalidOperationException("Unexpected fetch"));
        var error = await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(new(target), default, Start));
        Assert.Equal("The page is outside the permitted origin.", error.Message);
        Assert.Equal(0, fake.RequestCount);
    }

    [Fact]
    public async Task RequiredOriginAllowsEquivalentRedirectAndBlocksCrossOriginRedirect()
    {
        var seen = new List<string>();
        using var fake = new Fake((r, _) =>
        {
            seen.Add(r.RequestUri!.AbsoluteUri);
            return Task.FromResult(Redirect(seen.Count == 1 ? "HTTPS://EXAMPLE.ORG:443/next" : "https://example.net/private"));
        });
        var error = await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(Start, default, Start));
        Assert.Equal("The page is outside the permitted origin.", error.Message);
        Assert.Equal(new[] { Start.AbsoluteUri, "https://example.org/next" }, seen);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 6)]
    public async Task BoundsRedirectLoopAndHopCount(bool loop, int expectedRequests)
    {
        using var fake = new Fake((r, _) => Task.FromResult(Redirect(loop ? "#loop" : r.RequestUri!.AbsolutePath + "x")));
        await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(Start, default));
        Assert.Equal(expectedRequests, fake.RequestCount);
    }

    [Fact]
    public async Task ExtractsHtmlInDocumentOrderWithoutScriptsOrSubresources()
    {
        const string html = """
            <!doctype html><HEAD><title>Café &amp; Tea</title><base href="https://example.net/"></HEAD>
            <body><h1>Café &lt;menu&gt;</h1>
            <!-- skip this --><script>fake > <a href='/no'>script</a></script><style>.secret {}</style>
            <template><template></template><a href='/no2'>template</a></template>
            <p>Hello <span>world</span>!</p>
            <a data-unrelated=">" HREF='../page?a=1&amp;b=2'> Next <em>page</em> </a>
            <a href=../page?a=1&amp;b=2>duplicate</a>
            <a href="javascript:alert(1)">unsafe</a><a href="http://127.0.0.1/hidden">local</a>
            <img src="https://example.net/not-requested"><iframe src="/elsewhere">skip iframe</iframe>
            <a href="https://example.net/other">Other</a></body>
            """;
        using var fake = new Fake((_, _) => Task.FromResult(Page(html)));
        var page = await new WebPageReader(fake).Fetch(Start, default);
        Assert.Equal("Café & Tea", page.Title);
        Assert.StartsWith("Café <menu>\nHello world!\nNext page", page.Text);
        Assert.DoesNotContain("script", page.Text);
        Assert.DoesNotContain("template", page.Text);
        Assert.DoesNotContain("iframe", page.Text);
        Assert.DoesNotContain("secret", page.Text);
        Assert.Equal(new[]
        {
            new WebPageLink("Next page", new("https://example.org/page?a=1&b=2")),
            new WebPageLink("Other", new("https://example.net/other")),
        }, page.Links);
        Assert.Equal(1, fake.RequestCount);
    }

    [Fact]
    public async Task CapsTextTitleLabelsAndUniqueLinks()
    {
        var links = string.Concat(Enumerable.Range(0, WebPageReader.MaxLinks + 5).Select(i => $"<a href='/{i}'>{new string('l', 300)}</a>"));
        var body = $"<title>{new string('t', 300)}</title><p>{new string('a', WebPageReader.MaxTextChars + 1)}</p>{links}";
        using var fake = new Fake((_, _) => Task.FromResult(Page(body)));
        var page = await new WebPageReader(fake).Fetch(Start, default);
        Assert.Equal(256, page.Title.Length);
        Assert.Equal(WebPageReader.MaxTextChars, page.Text.Length);
        Assert.Equal(WebPageReader.MaxLinks, page.Links.Count);
        Assert.All(page.Links, link => Assert.Equal(160, link.Label.Length));
    }

    [Fact]
    public async Task DecodesGzipUtf8AndKeepsPlainTextPlain()
    {
        using var fake = new Fake((_, _) => Task.FromResult(Gzip("\uFEFFcafé\r\n &amp;\nnext", "text/plain")));
        var page = await new WebPageReader(fake).Fetch(Start, default);
        Assert.Equal("café\n&amp;\nnext", page.Text);
        Assert.Empty(page.Title);
        Assert.Empty(page.Links);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CapsWireBodyWithoutContentLengthAndCapsDecodedBody(bool compressed)
    {
        using var fake = new Fake((_, _) => Task.FromResult(compressed
            ? Gzip(new('x', WebPageReader.MaxBodyBytes + 1), "text/plain")
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new UnknownLengthStream(new byte[WebPageReader.MaxBodyBytes + 1]))
                {
                    Headers = { ContentType = new("text/plain") },
                },
            }));
        var error = await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(Start, default));
        Assert.Contains("size limit", error.Message);
    }

    [Fact]
    public async Task TransportErrorsAreSanitized()
    {
        using var fake = new Fake((_, _) => throw new HttpRequestException("http://private-information.example.org/data?key=secret"));
        var error = await Assert.ThrowsAsync<WebPageReadException>(() => new WebPageReader(fake).Fetch(Start, default));
        Assert.Equal("The page could not be read.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task CancellationReachesTransportAndIsNotReportedAsTimeout()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fake = new Fake(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var cts = new CancellationTokenSource();
        var fetch = new WebPageReader(fake).Fetch(Start, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.TryAddWithoutValidation("Location", target);
        return response;
    }

    private static HttpResponseMessage Page(string body, string type = "text/html") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static HttpResponseMessage Gzip(string body, string type)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true)) gzip.Write(Encoding.UTF8.GetBytes(body));
        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new(type);
        content.Headers.ContentEncoding.Add("gzip");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return send(request, cancellationToken);
        }
    }
}
