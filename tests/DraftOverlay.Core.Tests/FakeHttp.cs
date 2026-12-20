using System.Net;
using System.Text;

namespace DraftOverlay.Core.Tests;

/// <summary>Scriptable HttpMessageHandler: each request is answered by the next queued response for its path.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _routes = new();
    public List<Uri> Requests { get; } = new();

    public List<HttpRequestMessage> Messages { get; } = new();

    public FakeHttp On(string pathAndQueryPrefix, params Func<HttpResponseMessage>[] responses) =>
        OnRequest(pathAndQueryPrefix, responses.Select(r => (Func<HttpRequestMessage, HttpResponseMessage>)(_ => r())).ToArray());

    public FakeHttp OnRequest(string pathAndQueryPrefix, params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
    {
        if (!_routes.TryGetValue(pathAndQueryPrefix, out var q)) _routes[pathAndQueryPrefix] = q = new();
        foreach (var r in responses) q.Enqueue(r);
        return this;
    }

    public int CountFor(string prefix) => Requests.Count(r => r.PathAndQuery.StartsWith(prefix, StringComparison.Ordinal));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.RequestUri!);
        Messages.Add(request);
        var key = _routes.Keys.Where(k => request.RequestUri!.PathAndQuery.StartsWith(k, StringComparison.Ordinal))
                              .OrderByDescending(k => k.Length).FirstOrDefault();
        if (key is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var q = _routes[key];
        var make = q.Count > 1 ? q.Dequeue() : q.Peek(); // last response repeats
        return Task.FromResult(make(request));
    }

    public static Func<HttpResponseMessage> Json(string json) => () => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    public static Func<HttpResponseMessage> Bytes(byte[] bytes) => () => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    public static Func<HttpResponseMessage> Status(HttpStatusCode code) => () => new HttpResponseMessage(code);

    public static Func<HttpResponseMessage> Throws() => () => throw new HttpRequestException("connection reset");

    public static RetryPolicy NoWaitRetry(int attempts = 5) => new() { MaxAttempts = attempts, Delay = (_, _) => Task.CompletedTask };
}
