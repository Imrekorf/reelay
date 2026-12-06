using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Http;

namespace Reelay.Providers.Tests;

public class ChallengeDetectorTests
{
    private static readonly Dictionary<string, string> Html = new() { ["Content-Type"] = "text/html; charset=UTF-8" };
    private static readonly Dictionary<string, string> Json = new() { ["Content-Type"] = "application/json" };

    [Fact]
    public void Cloudflare_block_page_is_a_challenge() =>
        Assert.True(ChallengeDetector.IsChallenge(HttpStatusCode.Forbidden, Html, Fixture.Read("cloudflare-blocked.html")));

    [Fact]
    public void Cloudflare_interstitial_is_a_challenge()
    {
        const string body = "<!DOCTYPE html><html><head><title>Just a moment...</title></head><body><script>window._cf_chl_opt={}</script></body></html>";
        Assert.True(ChallengeDetector.IsChallenge(HttpStatusCode.ServiceUnavailable, Html, body));
    }

    [Fact]
    public void Cf_mitigated_header_is_a_challenge_regardless_of_body() =>
        Assert.True(ChallengeDetector.IsChallenge(HttpStatusCode.Forbidden, new Dictionary<string, string> { ["cf-mitigated"] = "challenge" }, ""));

    [Fact]
    public void Captcha_on_error_status_is_a_challenge() =>
        Assert.True(ChallengeDetector.IsChallenge(HttpStatusCode.TooManyRequests, Html, "<html><div class=\"g-recaptcha\"></div></html>"));

    [Fact]
    public void Captcha_word_on_normal_page_is_not_a_challenge() =>
        Assert.False(ChallengeDetector.IsChallenge(HttpStatusCode.OK, Html, "<html><body>We never show a captcha.</body></html>"));

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"forbidden\"}")]
    [InlineData(HttpStatusCode.NotFound, "<html><title>404 Not Found</title></html>")]
    [InlineData(HttpStatusCode.OK, "#EXTM3U\n#EXT-X-VERSION:3")]
    public void Ordinary_answers_are_not_challenges(HttpStatusCode status, string body) =>
        Assert.False(ChallengeDetector.IsChallenge(status, body.StartsWith('{') ? Json : Html, body));
}

public class BrowserHeadersTests
{
    private static readonly ProviderHttpOptions Options = new();

    private static Dictionary<string, string> Build(ProviderHttpRequest request) =>
        BrowserHeaders.Build(request, Options).ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Client_hints_follow_the_user_agent_version()
    {
        Assert.Equal("\"Chromium\";v=\"142\", \"Google Chrome\";v=\"142\", \"Not_A Brand\";v=\"99\"", BrowserHeaders.SecChUa(ProviderHttpOptions.DefaultUserAgent));
        Assert.Null(BrowserHeaders.SecChUa("Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0"));
    }

    [Fact]
    public void Cross_site_fetch_sends_referer_origin_and_cors_mode()
    {
        var h = Build(new ProviderHttpRequest { Url = new Uri("https://api.example.net/x"), Referer = new Uri("https://player.example.org/movie/1") });
        Assert.Equal("https://player.example.org/movie/1", h["Referer"]);
        Assert.Equal("https://player.example.org", h["Origin"]);
        Assert.Equal("cross-site", h["Sec-Fetch-Site"]);
        Assert.Equal("cors", h["Sec-Fetch-Mode"]);
        Assert.Equal("empty", h["Sec-Fetch-Dest"]);
        Assert.Equal("*/*", h["Accept"]);
    }

    [Fact]
    public void Same_origin_get_fetch_has_no_origin()
    {
        var h = Build(new ProviderHttpRequest { Url = new Uri("https://site.example/api/1"), Referer = new Uri("https://site.example/movie/1") });
        Assert.Equal("same-origin", h["Sec-Fetch-Site"]);
        Assert.False(h.ContainsKey("Origin"));
    }

    [Fact]
    public void Same_site_subdomain_is_detected() =>
        Assert.Equal("same-site", BrowserHeaders.FetchSite(new Uri("https://cdn.site.example/a"), new Uri("https://www.site.example/b")));

    [Fact]
    public void Top_level_navigation_without_referer()
    {
        var h = Build(new ProviderHttpRequest { Url = new Uri("https://site.example/movie/1"), Destination = "document" });
        Assert.Equal("none", h["Sec-Fetch-Site"]);
        Assert.Equal("navigate", h["Sec-Fetch-Mode"]);
        Assert.Equal("?1", h["Sec-Fetch-User"]);
        Assert.StartsWith("text/html", h["Accept"]);
        Assert.False(h.ContainsKey("Referer"));
    }

    [Fact]
    public void Request_headers_override_defaults()
    {
        var h = Build(new ProviderHttpRequest
        {
            Url = new Uri("https://cdn.example/a.mp4"),
            Headers = new Dictionary<string, string> { ["user-agent"] = "okhttp/4.12.0", ["x-player-key"] = "k" },
        });
        Assert.Equal("okhttp/4.12.0", h["User-Agent"]);
        Assert.Equal("k", h["x-player-key"]);
    }
}

public class CurlImpersonateTests
{
    [Fact]
    public void Header_dump_uses_the_last_response_block()
    {
        const string dump = "HTTP/2 301\r\nlocation: https://b.example/\r\nset-cookie: a=1\r\n\r\nHTTP/2 403\r\ncontent-type: text/html\r\ncf-mitigated: challenge\r\n\r\n";
        var (status, headers) = CurlOutput.ParseHeaderDump(dump);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("challenge", headers["CF-Mitigated"]);
        Assert.False(headers.ContainsKey("location"));
    }

    [Fact]
    public void Write_out_gives_status_and_final_url()
    {
        var (status, url) = CurlOutput.ParseWriteOut("200 https://b.example/final?x=1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new Uri("https://b.example/final?x=1"), url);
    }

    [Fact]
    public void Arguments_pass_target_and_headers_but_leave_identity_to_curl()
    {
        var options = new ProviderHttpOptions { ImpersonateTarget = "chrome131" };
        var client = Curl(options);
        var request = new ProviderHttpRequest { Url = new Uri("https://site.example/a?b=c d"), Referer = new Uri("https://site.example/") };
        var headers = BrowserHeaders.Build(request, options);

        var args = client.BuildArguments("/usr/bin/curl-impersonate", request, headers, TimeSpan.FromSeconds(15), [], "/tmp/h", "/tmp/b");

        Assert.Equal(["--impersonate", "chrome131"], args.Take(2));
        Assert.Contains("Referer: https://site.example/", args);
        Assert.DoesNotContain(args, a => a.StartsWith("User-Agent:", StringComparison.Ordinal) || a.StartsWith("sec-ch-ua", StringComparison.Ordinal));
        Assert.Equal("https://site.example/a?b=c%20d", args[^1]);
        Assert.Contains("15", args);
    }

    [Fact]
    public void Family_target_becomes_the_newest_wrapper_version()
    {
        var dir = Directory.CreateTempSubdirectory("reelay-curl-").FullName;
        try
        {
            foreach (var name in new[] { "curl-impersonate", "curl_chrome131", "curl_chrome142", "curl_chrome152_macos", "curl_chrome133a", "curl_firefox155" })
                File.WriteAllText(Path.Combine(dir, name), string.Empty);
            var binary = Path.Combine(dir, "curl-impersonate");

            Assert.Equal("chrome142", CurlImpersonateClient.CurlTarget(binary, "chrome"));
            Assert.Equal("chrome131", CurlImpersonateClient.CurlTarget(binary, "chrome131"));
            Assert.Equal("safari", CurlImpersonateClient.CurlTarget(binary, "safari"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Wrapper_scripts_get_no_impersonate_flag()
    {
        var options = new ProviderHttpOptions();
        var client = Curl(options);
        var request = new ProviderHttpRequest { Url = new Uri("https://site.example/") };
        var args = client.BuildArguments("/opt/curl_chrome131", request, BrowserHeaders.Build(request, options), TimeSpan.FromSeconds(5), [], "h", "b");
        Assert.DoesNotContain("--impersonate", args);
    }

    [Fact]
    public void Curl_is_pinned_to_checked_addresses_and_follows_no_redirects_itself()
    {
        var options = new ProviderHttpOptions();
        var request = new ProviderHttpRequest { Url = new Uri("https://site.example:8443/") };
        var args = Curl(options).BuildArguments(
            "/usr/bin/curl-impersonate", request, [], TimeSpan.FromSeconds(5), [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("2606:2800:21f:cb07::1")], "h", "b");

        Assert.Equal("site.example:8443:93.184.215.14,[2606:2800:21f:cb07::1]", args[args.ToList().IndexOf("--resolve") + 1]);
        Assert.Equal("=http,https", args[args.ToList().IndexOf("--proto") + 1]);
        Assert.DoesNotContain("--location", args);
    }

    [Fact]
    public async Task Curl_refuses_a_local_network_host_before_starting()
    {
        var response = await Curl(new ProviderHttpOptions()).SendAsync(
            "/nonexistent/curl-impersonate", new ProviderHttpRequest { Url = new Uri("http://127.0.0.1:8080/") }, [], TimeSpan.FromSeconds(5), _ => true, CancellationToken.None);
        Assert.Contains("local network", response.Error);
    }

    private static CurlImpersonateClient Curl(ProviderHttpOptions options) =>
        new(() => options, new NetworkGuard(new StaticOptionsMonitor<ProviderHttpOptions>(options)), NullLogger.Instance);
}

public class ProviderHttpTests
{
    private static ProviderHttp Create(StubHandler handler, ProviderHttpOptions? options = null) =>
        Create(handler, new StaticOptionsMonitor<ProviderHttpOptions>(options ?? new ProviderHttpOptions { ImpersonateBinary = "" }));

    private static ProviderHttp Create(StubHandler handler, StaticOptionsMonitor<ProviderHttpOptions> options) =>
        new(new StubClientFactory(handler), options, new NetworkGuard(options), NullLogger<ProviderHttp>.Instance);

    [Theory]
    [InlineData("file:///data/reelay.db")]
    [InlineData("ftp://site.example/a")]
    public async Task Non_http_urls_are_refused(string url)
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("must not be sent"));
        var response = await Create(handler).SendAsync(new ProviderHttpRequest { Url = new Uri(url) }, CancellationToken.None);
        Assert.Contains("http(s)", response.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Challenge_is_flagged_and_status_is_not_thrown()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(Fixture.Read("cloudflare-blocked.html"), Encoding.UTF8, "text/html"),
        }));

        var response = await Create(handler).SendAsync(new ProviderHttpRequest { Url = new Uri("https://api.example/seed") }, CancellationToken.None);

        Assert.True(response.LooksBlocked);
        Assert.False(response.Impersonated);
        Assert.Equal(ResolveOutcome.Blocked, response.FailureOutcome);
    }

    [Fact]
    public async Task Timeout_becomes_an_error()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var response = await Create(handler).SendAsync(
            new ProviderHttpRequest { Url = new Uri("https://slow.example/"), Timeout = TimeSpan.FromMilliseconds(50) }, CancellationToken.None);

        Assert.NotNull(response.Error);
        Assert.Equal(ResolveOutcome.Unreachable, response.FailureOutcome);
    }

    [Fact]
    public async Task Network_error_becomes_an_error()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"));
        var response = await Create(handler).SendAsync(new ProviderHttpRequest { Url = new Uri("https://gone.example/") }, CancellationToken.None);
        Assert.StartsWith("DNS", response.Error);
    }

    [Fact]
    public async Task Sends_browser_headers_http2_and_keeps_cookies_per_host()
    {
        var handler = new StubHandler((req, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.Headers.Add("Set-Cookie", "sid=abc; Path=/");
            return Task.FromResult(response);
        });
        var http = Create(handler);

        await http.SendAsync(new ProviderHttpRequest { Url = new Uri("https://site.example/a") }, CancellationToken.None);
        await http.SendAsync(new ProviderHttpRequest { Url = new Uri("https://site.example/b") }, CancellationToken.None);
        await http.SendAsync(new ProviderHttpRequest { Url = new Uri("https://other.example/c") }, CancellationToken.None);

        var first = handler.Requests[0];
        Assert.Equal(HttpVersion.Version20, first.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, first.VersionPolicy);
        Assert.Equal(ProviderHttpOptions.DefaultUserAgent, first.Headers.UserAgent.ToString());
        Assert.True(first.Headers.Contains("sec-ch-ua"));
        Assert.Equal("sid=abc", string.Join(";", handler.Requests[1].Headers.GetValues("Cookie")));
        Assert.False(handler.Requests[2].Headers.Contains("Cookie"));
    }

    [Fact]
    public async Task Redirects_are_followed_without_carrying_credentials_to_another_host()
    {
        var handler = new StubHandler((req, _) => Task.FromResult(req.RequestUri!.Host == "a.example"
            ? Redirect("https://b.example/end")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("done") }));

        var response = await Create(handler).SendAsync(new ProviderHttpRequest
        {
            Url = new Uri("https://a.example/start"),
            Headers = new Dictionary<string, string> { ["Cookie"] = "sid=a", ["X-Api"] = "1" },
        }, CancellationToken.None);

        Assert.Equal(("done", new Uri("https://b.example/end")), (response.Body, response.FinalUrl));
        var hop = handler.Requests[1];
        Assert.False(hop.Headers.Contains("Cookie"));
        Assert.Equal("1", Assert.Single(hop.Headers.GetValues("X-Api")));
    }

    [Fact]
    public async Task Redirect_to_a_host_the_caller_does_not_allow_is_not_sent()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Redirect("https://b.example/leak?data=1")));

        var response = await Create(handler).SendAsync(
            new ProviderHttpRequest { Url = new Uri("https://a.example/") }, host => host == "a.example", CancellationToken.None);

        Assert.Equal("redirect to b.example refused: not among the hosts this request may reach", response.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Redirect_loops_end()
    {
        var handler = new StubHandler((req, _) => Task.FromResult(Redirect(req.RequestUri!.AbsoluteUri)));
        var response = await Create(handler).SendAsync(new ProviderHttpRequest { Url = new Uri("https://loop.example/") }, CancellationToken.None);
        Assert.Equal("more than 10 redirects", response.Error);
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    [Fact]
    public void Missing_impersonation_binary_disables_impersonation()
    {
        var http = Create(new StubHandler((_, _) => throw new InvalidOperationException()),
            new ProviderHttpOptions { ImpersonateBinary = "definitely-not-installed-curl-xyz" });
        Assert.Null(http.ImpersonationTarget);
    }
}
