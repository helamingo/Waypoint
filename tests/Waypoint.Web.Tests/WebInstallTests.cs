using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Launcher.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebInstallTests
{
    [Fact]
    public async Task Empty_folder_reports_not_installed_without_throwing()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            Assert.False(runtime.HasLocalExile);
            var status = await runtime.StatusAsync();
            Assert.False(status.IsRelease);
            Assert.False(status.IsCheckout);
            Assert.False(status.HasClient);
            Assert.False(status.ClientDirectoryExists);
            Assert.Null(status.ReleaseVersion);
            var refresh = await runtime.RefreshAsync();
            Assert.NotNull(refresh);
            Assert.False(refresh.Ok);
            Assert.Contains("not installed", refresh.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(runtime.Snapshot);
            var setup = await runtime.SetupReleaseAsync(new SetupRequest("name", "pass", "pass"));
            Assert.NotNull(setup);
            Assert.False(setup.Ok);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public void Web_settings_store_round_trips_the_steam_account_name()
    {
        using var data = new TempDirectory();
        var store = new WebSettingsStore(data.Path);
        Assert.Null(store.SteamAccount);
        store.SteamAccount = "steam_user";
        Assert.Equal("steam_user", new WebSettingsStore(data.Path).SteamAccount);
        Assert.Contains("steam_user", File.ReadAllText(store.Path));
        store.SteamAccount = null;
        Assert.Null(new WebSettingsStore(data.Path).SteamAccount);
        store.Language = "ru";
        Assert.Equal("ru", new WebSettingsStore(data.Path).Language);
        store.Language = null;
        Assert.Null(new WebSettingsStore(data.Path).Language);
    }

    [Fact]
    public void Release_extraction_keeps_safe_unix_modes_and_makes_the_launcher_runnable()
    {
        int executable = unchecked((int)0x81ED0000);
        int readOnly = unchecked((int)0x81A40000);
        Assert.Equal(Convert.ToInt64("755", 8), Convert.ToInt64((uint)LocalExileReleases.UnixModeFor(executable, "app/GameServer.Gateway")!.Value));
        Assert.Equal(Convert.ToInt64("644", 8), Convert.ToInt64((uint)LocalExileReleases.UnixModeFor(readOnly, "release.json")!.Value));
        var fromLauncher = LocalExileReleases.UnixModeFor(0, LocalExileReleases.Launcher);
        Assert.NotNull(fromLauncher);
        Assert.True(fromLauncher.Value.HasFlag(UnixFileMode.UserExecute));
        Assert.Null(LocalExileReleases.UnixModeFor(0, "app/GameServer.Gateway"));
        Assert.Null(LocalExileReleases.UnixModeFor(0, "data/file"));
        Assert.Equal((UnixFileMode)0x1FF, LocalExileReleases.UnixModeFor(unchecked((int)0xFFFFFFFF), "data/file")!.Value);
    }

    [Fact]
    public void First_run_code_is_one_time_and_ignores_case_and_separators()
    {
        var setup = new FirstRunSetup();
        Assert.Matches(@"\A[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}\z", setup.Code);
        Assert.True(setup.Matches(setup.Code.ToLowerInvariant().Replace("-", " ")));
        Assert.False(setup.Matches("AAAAA-AAAAA"));
        Assert.False(setup.Claimed);
        Assert.True(setup.TryClaim());
        Assert.True(setup.Claimed);
        Assert.False(setup.TryClaim());
        setup.ReleaseClaim();
        Assert.False(setup.Claimed);
        Assert.True(setup.TryClaim());
    }

    [Fact]
    public async Task Setup_page_creates_the_first_administrator_with_the_console_code()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        WebApplication? app = null;
        try
        {
            app = WebHost.Build(options);
            await app.StartAsync();
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var baseUri = new Uri(address);
            string code = app.Services.GetRequiredService<FirstRunSetup>().Code;
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = new CookieContainer() })
            {
                BaseAddress = baseUri,
            };

            var login = await client.GetAsync("/Login");
            Assert.Contains("/Setup", await login.Content.ReadAsStringAsync());

            string token = TokenFrom(await (await client.GetAsync("/Setup")).Content.ReadAsStringAsync());
            var wrong = await client.PostAsync("/Setup", Form(("UserName", "admin"), ("Password", "TestPassword1234"),
                ("RepeatPassword", "TestPassword1234"), ("SetupCode", "AAAAA-AAAAA"), ("__RequestVerificationToken", token)));
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
            Assert.Contains("not correct", await wrong.Content.ReadAsStringAsync());
            Assert.False(app.Services.GetRequiredService<AdminUserStore>().HasUsers);

            token = TokenFrom(await (await client.GetAsync("/Setup")).Content.ReadAsStringAsync());
            var created = await client.PostAsync("/Setup", Form(("UserName", "admin"), ("Password", "TestPassword1234"),
                ("RepeatPassword", "TestPassword1234"), ("SetupCode", code.ToLowerInvariant().Replace("-", " ")), ("__RequestVerificationToken", token)));
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            Assert.Equal("/Login", created.Headers.Location?.OriginalString);
            var store = app.Services.GetRequiredService<AdminUserStore>();
            Assert.True(store.HasUsers);
            Assert.NotNull(store.Verify("admin", "TestPassword1234"));

            var closed = await client.GetAsync("/Setup");
            Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);
            Assert.Equal("/Login", closed.Headers.Location?.OriginalString);

            string loginToken = TokenFrom(await (await client.GetAsync("/Login")).Content.ReadAsStringAsync());
            var signedIn = await client.PostAsync("/Login", Form(("username", "admin"), ("password", "TestPassword1234"),
                ("returnUrl", "/"), ("__RequestVerificationToken", loginToken)));
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            Assert.Equal("/", signedIn.Headers.Location?.OriginalString);
        }
        finally
        {
            if (app is not null) await app.DisposeAsync();
            Directory.SetCurrentDirectory(previous);
        }
    }

    static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    static string TokenFrom(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "Antiforgery token was not rendered.");
        return match.Groups[1].Value;
    }
}
