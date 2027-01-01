using System.Diagnostics;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebSourceGuideTests
{
    static string Git(string workingDirectory, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        info.Environment["GIT_AUTHOR_NAME"] = "Test";
        info.Environment["GIT_AUTHOR_EMAIL"] = "test@example.com";
        info.Environment["GIT_COMMITTER_NAME"] = "Test";
        info.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {output} {error}");
        return output.Trim();
    }

    static string MakeBareUpstream(string root)
    {
        string work = Path.Combine(root, "upstream-work");
        string bare = Path.Combine(root, "upstream.git");
        Directory.CreateDirectory(work);
        Git(work, "init", "-b", "main");
        File.WriteAllText(Path.Combine(work, "marker.txt"), "source checkout marker\n");
        Git(work, "add", "marker.txt");
        Git(work, "commit", "-m", "initial");
        Git(root, "init", "--bare", bare);
        Git(work, "push", bare, "HEAD:main");
        Git(bare, "symbolic-ref", "HEAD", "refs/heads/main");
        return bare;
    }

    [Fact]
    public async Task Clones_source_checkout_into_an_empty_folder_and_audits_it()
    {
        using var root = new TempDirectory();
        string upstream = MakeBareUpstream(root.Path);
        string current = Path.Combine(root.Path, "panel-repo");
        string data = Path.Combine(root.Path, "data");
        string target = Path.Combine(root.Path, "new-checkout");
        Directory.CreateDirectory(current);
        var options = WebOptions.Parse(["--repo", current, "--data", data, "--listen", "http://127.0.0.1:0"]);
        string previousDirectory = Directory.GetCurrentDirectory();
        string previousUrl = WebRuntime.SourceUpstreamUrl;
        WebRuntime.SourceUpstreamUrl = upstream;
        using var runtime = new WebRuntime(options, new AuditLog(data));
        try
        {
            Assert.False((await runtime.CloneSourceCheckoutAsync(" "))!.Ok);
            var inside = await runtime.CloneSourceCheckoutAsync(Path.Combine(current, "nested"));
            Assert.False(inside!.Ok);
            Assert.Contains("outside", inside.Message);
            var dataInside = await runtime.CloneSourceCheckoutAsync(Path.Combine(data, "nested"));
            Assert.False(dataInside!.Ok);

            var result = await runtime.CloneSourceCheckoutAsync(target);
            Assert.True(result!.Ok, result.Message);
            Assert.Contains(target, result.Message);
            Assert.Equal("source checkout marker", File.ReadAllText(Path.Combine(target, "marker.txt")).Trim());
            Assert.True(Directory.Exists(Path.Combine(target, ".git")));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "source:clone" && e.Result == "ok" && e.Detail == target);

            string nonEmpty = Path.Combine(root.Path, "occupied");
            Directory.CreateDirectory(nonEmpty);
            File.WriteAllText(Path.Combine(nonEmpty, "keep.txt"), "x");
            var refused = await runtime.CloneSourceCheckoutAsync(nonEmpty);
            Assert.False(refused!.Ok);
            Assert.Contains("not empty", refused.Message);
            Assert.True(File.Exists(Path.Combine(nonEmpty, "keep.txt")));
        }
        finally
        {
            WebRuntime.SourceUpstreamUrl = previousUrl;
            Directory.SetCurrentDirectory(previousDirectory);
        }
    }
}
