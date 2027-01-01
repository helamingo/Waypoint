using Launcher.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Waypoint.Web.Pages;

public partial class Settings
{
    WebGitHubStatus? _github;
    string _githubToken = "";
    bool _githubBusy;
    string? _githubAction;
    string _bugRelayInput = "";
    bool _savingRelay;
    string? _message;
    bool _messageOk;
    bool _automaticBackups;
    bool _useLocalProfile;
    bool _hotReload;
    bool _captureAreaLayouts;
    bool _noBuild;
    bool _noExtract;

    protected override void OnInitialized()
    {
        _github = Runtime.GetGitHubStatus();
        _bugRelayInput = Runtime.BugRelaySetting ?? "";
        LoadLaunchSettings();
        GitHubRateLimit.Shared.Changed += OnGitHubRateLimitChanged;
    }

    void LoadLaunchSettings()
    {
        var launch = Runtime.LaunchSettings;
        _automaticBackups = launch.AutomaticBackups;
        _useLocalProfile = launch.UseLocalProfile;
        _hotReload = launch.HotReload;
        _captureAreaLayouts = launch.CaptureAreaLayouts;
        _noBuild = launch.NoBuild;
        _noExtract = launch.NoExtract;
    }

    async Task SaveLaunchAsync()
    {
        _message = null;
        try
        {
            var result = Runtime.SaveLaunchSettings(new WebLaunchSettings(_useLocalProfile, _automaticBackups, _hotReload,
                _noBuild, _noExtract, _captureAreaLayouts), await User());
            _messageOk = result.Ok;
            _message = result.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
    }

    void OnGitHubRateLimitChanged() => _ = InvokeAsync(() =>
    {
        _github = Runtime.GetGitHubStatus();
        StateHasChanged();
    });

    string BugRelayStatus => Runtime.BugReportRelayEndpoint is { } endpoint
        ? L.Text("Relay endpoint: {0}", endpoint)
        : L.Text("Local-only mode: no relay endpoint configured (set LOCALEXILE_BUG_RELAY_URL to enable uploads).");

    static string ToneClass(string? tone) => tone switch
    {
        "good" => "good",
        "warn" => "warn",
        "bad" => "bad",
        _ => "",
    };

    async Task<string> User() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "web";

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }

    async Task SaveGitHubTokenAsync()
    {
        if (_githubBusy) return;
        _githubBusy = true;
        _githubAction = L.Text("Checking GitHub token…");
        _message = null;
        try
        {
            var result = await Runtime.SaveGitHubTokenAsync(_githubToken, await User());
            _github = result.Status;
            _messageOk = result.Ok;
            _message = result.Message;
            if (result.Ok) _githubToken = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally
        {
            _githubBusy = false;
            _githubAction = null;
            _github = Runtime.GetGitHubStatus();
        }
    }

    async Task TestGitHubTokenAsync()
    {
        if (_githubBusy) return;
        _githubBusy = true;
        _githubAction = L.Text("Checking GitHub rate limit…");
        _message = null;
        try
        {
            var result = await Runtime.TestGitHubTokenAsync(_githubToken);
            _github = result.Status;
            _messageOk = result.Ok;
            _message = result.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally
        {
            _githubBusy = false;
            _githubAction = null;
            _github = Runtime.GetGitHubStatus();
        }
    }

    async Task ClearGitHubTokenAsync()
    {
        if (_githubBusy) return;
        _githubBusy = true;
        _githubAction = null;
        _message = null;
        try
        {
            var result = await Runtime.ClearGitHubTokenAsync(await User());
            _github = result.Status;
            _messageOk = result.Ok;
            _message = result.Message;
            if (result.Ok) _githubToken = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally
        {
            _githubBusy = false;
            _github = Runtime.GetGitHubStatus();
        }
    }

    async Task SaveBugRelayAsync()
    {
        if (_savingRelay) return;
        _savingRelay = true;
        _message = null;
        try
        {
            var result = await Runtime.SaveBugRelayAsync(_bugRelayInput, await User());
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is already running.");
            if (result?.Ok == true) _bugRelayInput = Runtime.BugRelaySetting ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _savingRelay = false; }
    }

    public void Dispose() => GitHubRateLimit.Shared.Changed -= OnGitHubRateLimitChanged;
}
