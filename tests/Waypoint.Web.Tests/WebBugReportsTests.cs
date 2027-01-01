using Launcher.Core;
using Launcher.Core.BugReports;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebBugReportsTests
{
    [Fact]
    public void New_report_records_environment_and_helper_formats_labels_and_submission_display()
    {
        var snapshot = new RuntimeSnapshot("/repo", "profile", "/repo/saves.db", "0123456789abcdef", "main", "0123456789abcdef", [], [], []);
        var report = WebBugReports.CreateNewReport(snapshot, " 0.10.0-beta ", " 3.29.3c ");
        Assert.True(BugReportId.IsValid(report.Id));
        Assert.Equal(BugReportStatus.Draft, report.Status);
        Assert.Equal(BugReportSource.Waypoint, report.Source);
        Assert.Equal(BugReportCategory.Gameplay, report.Category);
        Assert.Equal("0.10.0-beta", report.Environment!.ServerVersion);
        Assert.Equal("01234567", report.Environment.ServerCommit);
        Assert.Equal("3.29.3c", report.Environment.ClientVersion);
        Assert.Empty(report.Environment.ActiveMods);
        Assert.Equal("(Untitled)", WebBugReports.DisplaySummary(report));
        Assert.Equal("Draft", WebBugReports.StatusLabel(report.Status));
        Assert.False(WebBugReports.GetSubmissionDisplay(report).ShowBanner);

        report.Summary = "Test bug";
        report.Status = BugReportStatus.Reported;
        report.Submission = new BugReportSubmission { IssueNumber = 42, IssueUrl = "https://github.com/LocalExile/bug-reports/issues/42" };
        var submitted = WebBugReports.GetSubmissionDisplay(report);
        Assert.True(submitted.ShowBanner);
        Assert.False(submitted.IsError);
        Assert.Equal("Submitted as GitHub issue #42", submitted.Headline);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42", submitted.ValidatedIssueUrl);
        Assert.Equal(42, submitted.IssueNumber);

        report.Status = BugReportStatus.Failed;
        report.Submission = new BugReportSubmission { LastError = "HTTP 503: down" };
        var failed = WebBugReports.GetSubmissionDisplay(report);
        Assert.True(failed.ShowBanner);
        Assert.True(failed.IsError);
        Assert.Contains("HTTP 503: down", failed.Headline);
    }

    [Fact]
    public void Redacted_previews_keep_pob_code_and_scrub_private_names_and_paths()
    {
        var report = new BugReportDocument
        {
            Id = BugReportId.Generate(),
            Summary = "SecretHero crashed at /repo/Client",
            Environment = new BugReportEnvironment
            {
                ServerVersion = "0.10.0-beta",
                ServerCommit = "01234567",
                Os = "Linux",
                ActiveMods = ["SecretHero"],
            },
            Diagnostics = new BugReportDiagnostics
            {
                ServerTrace = "at /repo/Client/Game.exe as SecretHero",
                ExtraLogs = "token=abc123",
            },
        };
        Assert.Equal("(No PoB code attached)", WebBugReports.FormatRedactedPobPreview(report, ["SecretHero"], ["/repo"]));
        report.PobCode = "  eNqrVkrKKU0tKMrMK1GyUqquBgA5tgTk  ";
        Assert.Equal("eNqrVkrKKU0tKMrMK1GyUqquBgA5tgTk", WebBugReports.FormatRedactedPobPreview(report, ["SecretHero"], ["/repo"]));
        string diagnostics = WebBugReports.FormatRedactedDiagnosticsPreview(report, ["SecretHero"], ["/repo"]);
        Assert.DoesNotContain("SecretHero", diagnostics);
        Assert.Contains("<name>", diagnostics);
        Assert.DoesNotContain("/repo", diagnostics);
        Assert.Contains("<private-path>", diagnostics);
        Assert.Contains("=== Environment ===", diagnostics);
        Assert.Contains("Server: 0.10.0-beta", diagnostics);
    }

    [Fact]
    public void Web_settings_store_round_trips_the_bug_relay_url()
    {
        using var data = new TempDirectory();
        var store = new WebSettingsStore(data.Path);
        Assert.Null(store.BugRelayUrl);
        store.BugRelayUrl = " https://relay.example/v1/reports ";
        Assert.Equal("https://relay.example/v1/reports", store.BugRelayUrl);
        Assert.Equal("https://relay.example/v1/reports", new WebSettingsStore(data.Path).BugRelayUrl);
        store.BugRelayUrl = null;
        Assert.Null(new WebSettingsStore(data.Path).BugRelayUrl);
    }

    [Fact]
    public async Task Web_runtime_bug_report_lifecycle_and_relay_setting()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        string? previousRelay = Environment.GetEnvironmentVariable(BugReportRelayClient.EnvRelayUrlVariable);
        Environment.SetEnvironmentVariable(BugReportRelayClient.EnvRelayUrlVariable, null);
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            Assert.Empty(runtime.BugReportsOverview().Reports);

            var created = await runtime.CreateBugReportAsync("admin");
            Assert.True(created.Ok, created.Message);
            var report = Assert.IsType<BugReportDocument>(created.Report);
            Assert.Single(runtime.BugReportsOverview().Reports);

            var tooLong = await runtime.SaveBugReportAsync(new WebBugReportEdit(
                report.Id, "Valid summary", new string('a', BugReportLimits.MaxDescriptionLength + 1), BugReportCategory.Combat), "admin");
            Assert.False(tooLong.Ok);

            var saved = await runtime.SaveBugReportAsync(new WebBugReportEdit(
                report.Id, "  Something broke  ", "Steps to reproduce", BugReportCategory.Combat), "admin");
            Assert.True(saved.Ok, saved.Message);
            var stored = runtime.BugReportsOverview().Reports.Single();
            Assert.Equal("Something broke", stored.Summary);
            Assert.Equal("Steps to reproduce", stored.Description);
            Assert.Equal(BugReportCategory.Combat, stored.Category);

            var tooShort = await runtime.SendBugReportAsync(new WebBugReportEdit(
                report.Id, "x", "Steps", BugReportCategory.Combat), "admin");
            Assert.False(tooShort.Ok);
            Assert.Contains("at least 3", tooShort.Message);

            Assert.False((await runtime.SaveBugRelayAsync("not a url", "admin"))!.Ok);
            Assert.True((await runtime.SaveBugRelayAsync("off", "admin"))!.Ok);
            Assert.Null(runtime.BugReportRelayEndpoint);
            Assert.True((await runtime.SaveBugRelayAsync("https://relay.example/v1/reports", "admin"))!.Ok);
            Assert.Equal("https://relay.example/v1/reports", runtime.BugReportRelayEndpoint);
            Assert.True((await runtime.SaveBugRelayAsync("", "admin"))!.Ok);
            Assert.Equal(BugReportRelayClient.DefaultRelayUrl, runtime.BugReportRelayEndpoint);

            Assert.True((await runtime.DeleteBugReportAsync(report.Id, "admin")).Ok);
            Assert.Empty(runtime.BugReportsOverview().Reports);
            Assert.False((await runtime.DeleteBugReportAsync(report.Id, "admin")).Ok);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BugReportRelayClient.EnvRelayUrlVariable, previousRelay);
            Directory.SetCurrentDirectory(previous);
        }
    }
}
