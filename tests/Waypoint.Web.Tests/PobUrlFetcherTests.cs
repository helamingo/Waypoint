using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class PobUrlFetcherTests
{
    [Fact]
    public async Task Import_refuses_a_sharing_url_before_any_previewed_content_is_required()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            var result = await runtime.ImportPobAsync(new WebPobImportRequest("https://pobb.in/abc", false, "acc", true, "Char", "Standard"), "admin");
            Assert.False(result.Ok);
            Assert.Contains("preview", result.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
