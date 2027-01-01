using System.Text.Json;

namespace Waypoint.Web;

/// <summary>Launch and backup options persisted by the panel for the adapter and live.ps1 operations.</summary>
public sealed record WebLaunchSettings(
    bool UseLocalProfile,
    bool AutomaticBackups,
    bool HotReload,
    bool NoBuild,
    bool NoExtract,
    bool CaptureAreaLayouts);

/// <summary>Periodic backup schedule persisted by the panel; while enabled the host checks it every few seconds.</summary>
public sealed record WebAutoBackupSettings(bool Enabled, int IntervalHours);

/// <summary>Small panel-level preferences kept beside the admin store and audit log. Never holds passwords or tokens:
/// the Steam account name is only used to reuse DepotDownloader's own remembered sign-in; the sign-in itself stays in
/// DepotDownloader's isolated storage. Player-facing addresses and the patch relay port are preferences; the server's
/// bind/public address itself lives in the LocalExile config file.</summary>
public sealed class WebSettingsStore
{
    sealed record Data(
        string? SteamAccount = null,
        string? PlayerHost = null,
        string? GatewayHost = null,
        bool? RemotePlayers = null,
        int? PatchRelayPort = null,
        string? Language = null,
        string[]? ModRepositories = null,
        string? BugRelayUrl = null,
        int[]? TrustedPullRequests = null,
        bool? UseLocalProfile = null,
        bool? AutomaticBackups = null,
        bool? HotReload = null,
        bool? NoBuild = null,
        bool? NoExtract = null,
        bool? CaptureAreaLayouts = null,
        bool? AutoBackupEnabled = null,
        int? AutoBackupIntervalHours = null,
        WebMapLayers? MapLayers = null);

    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    readonly object _gate = new();
    readonly string _path;
    Data _data = new();

    public WebSettingsStore(string dataDirectory)
    {
        _path = System.IO.Path.Combine(dataDirectory, "web-settings.json");
        try
        {
            if (!File.Exists(_path)) return;
            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), JsonOptions);
            if (data is not null) _data = data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _data = new();
        }
    }

    public string Path => _path;

    public string? SteamAccount
    {
        get { lock (_gate) return _data.SteamAccount; }
        set { lock (_gate) Save(_data with { SteamAccount = string.IsNullOrWhiteSpace(value) ? null : value }); }
    }

    public string? PlayerHost
    {
        get { lock (_gate) return _data.PlayerHost; }
    }

    public string? GatewayHost
    {
        get { lock (_gate) return _data.GatewayHost; }
    }

    public bool? RemotePlayers
    {
        get { lock (_gate) return _data.RemotePlayers; }
    }

    public int? PatchRelayPort
    {
        get { lock (_gate) return _data.PatchRelayPort; }
    }

    /// <summary>The panel's interface language tag (one of <c>L.Languages</c>); null follows English until one is chosen.</summary>
    public string? Language
    {
        get { lock (_gate) return _data.Language; }
        set { lock (_gate) Save(_data with { Language = string.IsNullOrWhiteSpace(value) ? null : value }); }
    }

    /// <summary>Third-party mod repositories the administrator added, as canonical <c>owner/name[/tree/branch]</c> selections.</summary>
    public IReadOnlyList<string> ModRepositories
    {
        get { lock (_gate) return _data.ModRepositories is { Length: > 0 } repositories ? [.. repositories] : []; }
    }

    public void SetModRepositories(IEnumerable<string> repositories)
    {
        var items = repositories.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        lock (_gate) Save(_data with { ModRepositories = items.Length > 0 ? items : null });
    }

    /// <summary>Optional bug-report relay URL override; null uses the default relay, "off" disables uploads.</summary>
    public string? BugRelayUrl
    {
        get { lock (_gate) return _data.BugRelayUrl; }
        set { lock (_gate) Save(_data with { BugRelayUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim() }); }
    }

    public bool IsPullRequestTrusted(int number)
    {
        lock (_gate) return _data.TrustedPullRequests?.Contains(number) == true;
    }

    public void TrustPullRequest(int number)
    {
        lock (_gate)
        {
            var trusted = _data.TrustedPullRequests ?? [];
            if (trusted.Contains(number)) return;
            Save(_data with { TrustedPullRequests = [.. trusted, number] });
        }
    }

    public WebLaunchSettings LaunchSettings
    {
        get
        {
            lock (_gate)
                return new(_data.UseLocalProfile ?? true, _data.AutomaticBackups ?? true, _data.HotReload ?? true,
                    _data.NoBuild ?? false, _data.NoExtract ?? false, _data.CaptureAreaLayouts ?? false);
        }
    }

    public void SaveLaunchSettings(WebLaunchSettings settings)
    {
        lock (_gate) Save(_data with
        {
            UseLocalProfile = settings.UseLocalProfile,
            AutomaticBackups = settings.AutomaticBackups,
            HotReload = settings.HotReload,
            NoBuild = settings.NoBuild,
            NoExtract = settings.NoExtract,
            CaptureAreaLayouts = settings.CaptureAreaLayouts,
        });
    }

    public WebMapLayers MapLayers
    {
        get { lock (_gate) return _data.MapLayers ?? new(); }
    }

    public void SaveMapLayers(WebMapLayers layers)
    {
        lock (_gate) Save(_data with { MapLayers = layers });
    }

    public WebAutoBackupSettings AutoBackupSettings
    {
        get { lock (_gate) return new(_data.AutoBackupEnabled ?? false, _data.AutoBackupIntervalHours ?? 24); }
    }

    public void SaveAutoBackupSettings(WebAutoBackupSettings settings)
    {
        lock (_gate) Save(_data with
        {
            AutoBackupEnabled = settings.Enabled,
            AutoBackupIntervalHours = settings.IntervalHours,
        });
    }

    public void SaveNetwork(string playerHost, string gatewayHost, bool remotePlayers, int patchRelayPort)
    {
        lock (_gate) Save(_data with
        {
            PlayerHost = playerHost,
            GatewayHost = gatewayHost,
            RemotePlayers = remotePlayers,
            PatchRelayPort = patchRelayPort,
        });
    }

    void Save(Data data)
    {
        _data = data;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_data, JsonOptions));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, _path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A preference that cannot be saved must not break an operation that already succeeded.
        }
    }
}
