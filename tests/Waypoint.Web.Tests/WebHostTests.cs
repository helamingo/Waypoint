using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebHostTests
{
    [Fact]
    public async Task Host_requires_auth_sets_headers_and_protects_logout_and_hub()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(repo.Path, "scripts", "dev"));
        Directory.CreateDirectory(Path.Combine(repo.Path, "logs"));
        File.WriteAllText(Path.Combine(repo.Path, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo.Path, "scripts", "dev", "live.ps1"), "# test");
        File.WriteAllText(Path.Combine(repo.Path, "logs", "live-gateway.log"), "gateway log line\n");
        var users = new AdminUserStore(Path.Combine(data.Path, "auth"));
        users.Add("admin", "TestPassword1234");
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previousDirectory = Directory.GetCurrentDirectory();
        WebApplication? app = null;
        try
        {
            app = WebHost.Build(options);
            await app.StartAsync();
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var baseUri = new Uri(address);
            string sameOrigin = baseUri.GetLeftPart(UriPartial.Authority);

            using var anonymous = Client(baseUri);
            var protectedPage = await anonymous.GetAsync("/mods");
            Assert.Equal(HttpStatusCode.Redirect, protectedPage.StatusCode);
            Assert.Contains("/Login", protectedPage.Headers.Location?.OriginalString);
            var protectedDownload = await anonymous.GetAsync("/logs/download/Gateway");
            Assert.Equal(HttpStatusCode.Redirect, protectedDownload.StatusCode);
            var protectedPack = await anonymous.GetAsync("/connect/player-pack.zip");
            Assert.Equal(HttpStatusCode.Redirect, protectedPack.StatusCode);
            var protectedClientPack = await anonymous.GetAsync("/connect/client-pack.zip");
            Assert.Equal(HttpStatusCode.Redirect, protectedClientPack.StatusCode);
            var protectedUpload = await anonymous.GetAsync("/install/upload");
            Assert.Equal(HttpStatusCode.Redirect, protectedUpload.StatusCode);
            var protectedPob = await anonymous.GetAsync("/pob");
            Assert.Equal(HttpStatusCode.Redirect, protectedPob.StatusCode);
            var protectedCrafter = await anonymous.GetAsync("/crafter");
            Assert.Equal(HttpStatusCode.Redirect, protectedCrafter.StatusCode);

            using (var scopeA = app.Services.CreateScope())
            using (var scopeB = app.Services.CreateScope())
            {
                var first = scopeA.ServiceProvider.GetRequiredService<PendingConfirmations>();
                Assert.Same(first, scopeA.ServiceProvider.GetRequiredService<PendingConfirmations>());
                Assert.NotSame(first, scopeB.ServiceProvider.GetRequiredService<PendingConfirmations>());
            }

            var loginPage = await anonymous.GetAsync("/Login");
            Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
            Assert.Equal("nosniff", Header(loginPage, "X-Content-Type-Options"));
            Assert.Equal("DENY", Header(loginPage, "X-Frame-Options"));
            Assert.Equal("no-referrer", Header(loginPage, "Referrer-Policy"));
            string csp = Header(loginPage, "Content-Security-Policy");
            Assert.Contains("default-src 'self'", csp);
            Assert.Contains("connect-src 'self'", csp);
            Assert.DoesNotContain("ws:", csp);
            // Missing antiforgery token must be rejected on POST.
            var noToken = await anonymous.PostAsync("/Login", Form(("username", "admin"), ("password", "TestPassword1234")));
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);

            using var client = Client(baseUri);
            string token = await Token(client, "/Login");
            var wrong = await client.PostAsync("/Login", Form(("username", "nobody"), ("password", "WrongPassword1234"),
                ("returnUrl", "/"), ("__RequestVerificationToken", token)));
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
            Assert.Contains("Incorrect user name or password", await wrong.Content.ReadAsStringAsync());

            token = await Token(client, "/Login");
            var login = await client.PostAsync("/Login", Form(("username", "admin"), ("password", "TestPassword1234"),
                ("returnUrl", "/"), ("__RequestVerificationToken", token)));
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/", login.Headers.Location?.OriginalString);
            string setCookie = string.Join(";", login.Headers.TryGetValues("Set-Cookie", out var values) ? values : []);
            Assert.Contains("waypoint-web.auth=", setCookie);
            Assert.Contains("httponly", setCookie.ToLowerInvariant());
            Assert.Contains("samesite=strict", setCookie.ToLowerInvariant());

            var home = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            Assert.Contains("Server overview", await home.Content.ReadAsStringAsync());
            Assert.Equal("nosniff", Header(home, "X-Content-Type-Options"));

            var download = await client.GetAsync("/logs/download/Gateway");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Contains("gateway log line", await download.Content.ReadAsStringAsync());

            using (var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1"))
            {
                crossOrigin.Headers.Add("Origin", "http://evil.example");
                var response = await client.SendAsync(crossOrigin);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
            using (var sameOriginRequest = new HttpRequestMessage(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1"))
            {
                sameOriginRequest.Headers.Add("Origin", sameOrigin);
                var response = await client.SendAsync(sameOriginRequest);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var logoutGet = await client.GetAsync("/Logout");
            Assert.Equal(HttpStatusCode.OK, logoutGet.StatusCode);
            string logoutToken = TokenFrom(await logoutGet.Content.ReadAsStringAsync());
            var logoutPost = await client.PostAsync("/Logout", Form(("__RequestVerificationToken", logoutToken)));
            Assert.Equal(HttpStatusCode.Redirect, logoutPost.StatusCode);
            Assert.Equal("/Login", logoutPost.Headers.Location?.OriginalString);
            var afterLogout = await client.GetAsync("/mods");
            Assert.Equal(HttpStatusCode.Redirect, afterLogout.StatusCode);

            // Changing the user name must not dodge the login lockout: the throttle is keyed by the client address.
            for (int i = 0; i < 5; i++)
            {
                string loginToken = await Token(client, "/Login");
                var failed = await client.PostAsync("/Login", Form(("username", "guess" + i), ("password", "WrongPassword1234"),
                    ("returnUrl", "/"), ("__RequestVerificationToken", loginToken)));
                Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
            }
            string lockedToken = await Token(client, "/Login");
            var locked = await client.PostAsync("/Login", Form(("username", "admin"), ("password", "TestPassword1234"),
                ("returnUrl", "/"), ("__RequestVerificationToken", lockedToken)));
            Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
            Assert.Contains("Too many failed attempts", await locked.Content.ReadAsStringAsync());
        }
        finally
        {
            if (app is not null) await app.DisposeAsync();
            Directory.SetCurrentDirectory(previousDirectory);
        }
    }

    static HttpClient Client(Uri baseUri) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = true,
        CookieContainer = new CookieContainer(),
    }) { BaseAddress = baseUri };

    static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.Single() : "";

    static async Task<string> Token(HttpClient client, string path) =>
        TokenFrom(await (await client.GetAsync(path)).Content.ReadAsStringAsync());

    static string TokenFrom(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "Antiforgery token was not rendered.");
        return match.Groups[1].Value;
    }
}
