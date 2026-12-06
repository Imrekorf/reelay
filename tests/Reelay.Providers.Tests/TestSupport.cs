using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Http;

namespace Reelay.Providers.Tests;

internal static class Fixture
{
    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}

internal static class Media
{
    public static readonly MediaRef FightClub = new(MediaKind.Movie, 550, "tt0137523", "Fight Club", 1999);
    public static readonly MediaRef GameOfThronesS1E1 = new(MediaKind.Tv, 1399, "tt0944947", "Game of Thrones", 2011, 1, 1);
    public static readonly MediaRef AvatarFireAndAsh = new(MediaKind.Movie, 83533, "tt1757678", "Avatar: Fire and Ash", 2025);
}

/// <summary>An <see cref="IProviderHttp"/> answering from a function; records requests.</summary>
internal sealed class FakeHttp(Func<ProviderHttpRequest, ProviderHttpResponse> answer) : IProviderHttp
{
    public List<ProviderHttpRequest> Requests { get; } = [];
    public string UserAgent => ProviderHttpOptions.DefaultUserAgent;
    public string? ImpersonationTarget => null;

    public Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add(request);
        return Task.FromResult(answer(request));
    }

    public static ProviderHttpResponse Ok(string body, Uri? url = null) => new() { StatusCode = HttpStatusCode.OK, Body = body, FinalUrl = url };
    public static ProviderHttpResponse Status(HttpStatusCode status, string body = "") => new() { StatusCode = status, Body = body };
}

internal static class Contexts
{
    public static ProviderContext Create(IProviderHttp http, IReadOnlyDictionary<string, string?>? settings = null) => new()
    {
        Settings = settings ?? new Dictionary<string, string?>(),
        Http = http,
        Logger = NullLogger.Instance,
    };
}

/// <summary>HttpMessageHandler answering from a function.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return answer(request, cancellationToken);
    }
}

internal sealed class StubClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
}

internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
