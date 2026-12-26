using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class WebOptionsTests
{
    static TempDirectory Checkout()
    {
        var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "scripts", "dev"));
        File.WriteAllText(Path.Combine(temp.Path, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(temp.Path, "scripts", "dev", "live.ps1"), "# test");
        return temp;
    }

    [Fact]
    public void Defaults_to_loopback_http_and_accepts_a_checkout()
    {
        using var repo = Checkout();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path]);
        Assert.Equal(repo.Path, options.RepoPath);
        Assert.Equal(data.Path, options.DataDirectory);
        Assert.Equal("http://127.0.0.1:8787", options.ListenUrl);
        Assert.True(options.IsLoopback);
        Assert.False(options.IsHttps);
        Assert.False(options.AllowInsecureHttp);
    }

    [Fact]
    public void Https_lan_address_is_not_loopback()
    {
        using var repo = Checkout();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "https://0.0.0.0:8787/"]);
        Assert.True(options.IsHttps);
        Assert.False(options.IsLoopback);
        Assert.Equal("https://0.0.0.0:8787", options.ListenUrl);
    }

    [Fact]
    public void Rejects_unknown_or_missing_arguments()
    {
        using var repo = Checkout();
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--bogus"]));
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--data", repo.Path]));
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--repo", repo.Path, "--listen", "ftp://127.0.0.1:1"]));
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--repo", repo.Path, "--listen"]));
    }

    [Fact]
    public void Accepts_a_new_or_empty_folder_for_web_install()
    {
        using var holder = new TempDirectory();
        string missing = Path.Combine(holder.Path, "new", "LocalExile");
        var fromMissing = WebOptions.Parse(["--repo", missing]);
        Assert.Equal(missing, fromMissing.RepoPath);
        string empty = Path.Combine(holder.Path, "empty");
        Directory.CreateDirectory(empty);
        Assert.Equal(empty, WebOptions.Parse(["--repo", empty]).RepoPath);
    }

    [Fact]
    public void Accepts_a_new_folder_that_only_holds_the_panel_log_from_an_earlier_start()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "logs"));
        File.WriteAllText(Path.Combine(temp.Path, "logs", "waypoint-web.log"), "starting");
        Assert.Equal(temp.Path, WebOptions.Parse(["--repo", temp.Path]).RepoPath);
        File.WriteAllText(Path.Combine(temp.Path, "logs", "other.log"), "someone else's file");
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--repo", temp.Path]));
    }

    [Fact]
    public void Rejects_folder_that_is_neither_checkout_nor_release()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "unrelated.txt"), "not a LocalExile folder");
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--repo", temp.Path]));
    }

    [Fact]
    public void Rejects_a_file_as_the_repository()
    {
        using var temp = new TempDirectory();
        string file = Path.Combine(temp.Path, "file.txt");
        File.WriteAllText(file, "x");
        Assert.Throws<ArgumentException>(() => WebOptions.Parse(["--repo", file]));
    }
}
