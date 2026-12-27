using System.IO.Pipes;
using System.Net;
using Launcher.Core;
using Waypoint;
using Waypoint.Pob;

static class SharedChecks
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

    static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    public static async Task RunAsync(Action<bool, string> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "waypoint-shared-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using (var first = CheckoutLock.TryAcquire(folder))
            {
                check(first is not null, "shared checkout lock admits its first holder");
                check(CheckoutLock.TryAcquire(folder) is null, "shared checkout lock refuses a second holder");
                using var other = CheckoutLock.TryAcquire(Path.Combine(folder, "other"));
                check(other is not null, "shared checkout lock is scoped to one checkout folder");
            }
            using (var again = CheckoutLock.TryAcquire(folder))
                check(again is not null, "shared checkout lock can be acquired again after release");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        int pid = Random.Shared.Next(100_000, 900_000);
        using (var server = new NamedPipeServerStream(GatewayStopSignal.PipeName(pid), PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            Task waiting = server.WaitForConnectionAsync();
            check(await GatewayStopSignal.SendAsync(pid, TimeSpan.FromSeconds(5)), "shared Gateway stop pipe delivers the same-user stop signal");
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        check(!await GatewayStopSignal.SendAsync(Random.Shared.Next(100_000, 900_000), TimeSpan.FromMilliseconds(250)),
            "shared Gateway stop pipe reports a missing pipe without throwing");
        check(GatewayStopSignal.RunningIn(Path.Combine(Path.GetTempPath(), "waypoint-missing-" + Guid.NewGuid().ToString("N"))).Count == 0,
            "shared Gateway process lookup finds nothing for an install folder with no running server");

        check(GatewayMetadata.HasType(typeof(CrafterCatalog).Assembly.Location, "CrafterCatalog"),
            "shared Gateway metadata reads a type from an assembly");
        check(GatewayMetadata.HasTypeMethod(typeof(LabLayoutParser).Assembly.Location, "LabyrinthDay", "Listing") == false,
            "shared Gateway metadata does not confuse another type's method with the requested type");
        check(GatewayMetadata.HasMethod(typeof(CrafterCatalog).Assembly.Location, "HasCrafter"),
            "shared Gateway metadata finds a listing method across types");
        check(GatewayMetadata.HasType(Path.Combine(Path.GetTempPath(), "waypoint-missing.dll"), "ItemCrafter") == false,
            "shared Gateway metadata treats a missing assembly as unsupported");

        string[] requests;
        var unsupported = new StubHandler(_ => Redirect("https://evil.example/raw"));
        using (var http = new HttpClient(unsupported))
        {
            bool rejected = false;
            try { await PobUrlFetcher.FetchAsync("https://pobb.in/abc", http); }
            catch (InvalidOperationException e) { rejected = e.Message.Contains("unsupported"); }
            check(rejected && unsupported.Requests.Select(u => u.AbsoluteUri).SequenceEqual(["https://pobb.in/pob/abc"]),
                "shared PoB fetcher rejects a redirect to an unsupported host without following it");
        }
        var followed = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/raw", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("eNqBUILD") }
            : Redirect("https://pobb.in/pob/abc/raw"));
        using (var http = new HttpClient(followed))
        {
            string text = await PobUrlFetcher.FetchAsync("https://pobb.in/abc", http);
            requests = [.. followed.Requests.Select(u => u.AbsoluteUri)];
            check(text == "eNqBUILD" && requests.SequenceEqual(["https://pobb.in/pob/abc", "https://pobb.in/pob/abc/raw"]),
                "shared PoB fetcher follows a redirect on a supported host");
        }
        var badPort = new StubHandler(_ => Redirect("https://pobb.in:8443/pob/abc/raw"));
        using (var http = new HttpClient(badPort))
        {
            bool rejected = false;
            try { await PobUrlFetcher.FetchAsync("https://pobb.in/abc", http); }
            catch (InvalidOperationException e) { rejected = e.Message.Contains("port"); }
            check(rejected && badPort.Requests.Count == 1, "shared PoB fetcher rejects a redirect to a non-default port");
        }
        var endless = new StubHandler(_ => Redirect("https://pobb.in/pob/abc"));
        using (var http = new HttpClient(endless))
        {
            bool rejected = false;
            try { await PobUrlFetcher.FetchAsync("https://pobb.in/abc", http); }
            catch (InvalidOperationException e) { rejected = e.Message.Contains("Too many redirects"); }
            check(rejected && endless.Requests.Count == 6, "shared PoB fetcher caps redirect hops");
        }
    }
}
