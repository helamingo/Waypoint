using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebLaunchSaveResult(bool Ok, string Message);

public sealed partial class WebRuntime
{
    /// <summary>The persisted launch and backup options applied to adapter operations and Start servers.</summary>
    public WebLaunchSettings LaunchSettings => _webSettings.LaunchSettings;

    /// <summary>Full launch switches are for source checkouts; every install can choose automatic backups.</summary>
    public bool CanConfigureSourceLaunch => IsCheckout && !IsRelease;

    public WebLaunchSaveResult SaveLaunchSettings(WebLaunchSettings settings, string? actor = null)
    {
        _webSettings.SaveLaunchSettings(settings);
        Settings = Settings with
        {
            UseLocalProfile = settings.UseLocalProfile,
            AutomaticBackups = settings.AutomaticBackups,
            HotReload = settings.HotReload,
            CaptureAreaLayouts = settings.CaptureAreaLayouts,
        };
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        Audit.Write(user, null, "settings:launch", "ok",
            $"skipBuild={settings.NoBuild}, skipDataCheck={settings.NoExtract}, hotReload={settings.HotReload}, "
            + $"localProfile={settings.UseLocalProfile}, captureAreaLayouts={settings.CaptureAreaLayouts}, automaticBackups={settings.AutomaticBackups}");
        return new(true, L.Text("Launch settings saved."));
    }

    /// <summary>The live.ps1 arguments for a mode from the persisted switches and what the script declares.</summary>
    internal static List<string> SourceLiveArguments(WebLiveMode mode, bool noBuild, bool noExtract, bool hotReload,
        bool scriptHasNoHotReload, bool captureAreaLayouts, bool scriptHasWalkmaps)
    {
        if (mode == WebLiveMode.StopAll) return ["-Stop"];
        var args = new List<string> { "-NoClient" };
        if (noBuild) args.Add("-NoBuild");
        if (noExtract) args.Add("-NoExtract");
        if (!hotReload && scriptHasNoHotReload) args.Add("-NoHotReload");
        if (captureAreaLayouts && scriptHasWalkmaps) args.Add("-Walkmaps");
        return args;
    }
}
