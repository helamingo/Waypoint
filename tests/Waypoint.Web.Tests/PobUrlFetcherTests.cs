using System.Net;
using Waypoint.Pob;

namespace Waypoint.Web.Tests;

public sealed class PobUrlFetcherTests
{
    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task Redirect_to_an_unsupported_host_is_rejected_without_following_it()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://evil.example/raw") },
        });
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PobUrlFetcher.FetchAsync("https://pobb.in/abc", http));
        Assert.Contains("unsupported", error.Message);
        Assert.Equal(["https://pobb.in/pob/abc"], handler.Requests.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public async Task Redirect_on_a_supported_host_is_followed_with_a_bounded_number_of_hops()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/raw", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("eNqBUILD") }
            : new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://pobb.in/pob/abc/raw") },
            });
        using var http = new HttpClient(handler);
        string text = await PobUrlFetcher.FetchAsync("https://pobb.in/abc", http);
        Assert.Equal("eNqBUILD", text);
        Assert.Equal(["https://pobb.in/pob/abc", "https://pobb.in/pob/abc/raw"], handler.Requests.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public async Task Endless_redirects_are_refused()
    {
        var handler = new StubHandler(request => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://pobb.in/pob/abc") },
        });
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PobUrlFetcher.FetchAsync("https://pobb.in/abc", http));
        Assert.Contains("Too many redirects", error.Message);
        Assert.Equal(6, handler.Requests.Count);
    }
}
