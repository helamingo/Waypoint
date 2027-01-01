using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core;
using Launcher.Core.BugReports;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;
using Waypoint;
using Waypoint.Pob;

namespace Waypoint.Web;

public enum WebLiveMode { StartServers, StopAll }

public sealed record WebOperationResult(bool Ok, string Message, RuntimeSnapshot? Snapshot, bool Busy = false, bool Cancelled = false);

/// <summary>The outcome of a server start/stop: a process exit code, null when another operation held the panel,
/// and whether the administrator stopped the operation with Cancel.</summary>
public sealed record WebLiveResult(int? Code, bool Cancelled = false);

sealed record WebInspection(bool Ok, RuntimeSnapshot? Snapshot, string? Error);
sealed record DevHostLease(Process Host, int Port);

public sealed record WebRelease(LocalExileRelease Release, bool Installed, bool Newer, bool Latest);

/// <summary>What the Install &amp; setup page shows about the managed folder. Read-only and safe for an empty folder.</summary>
public sealed record WebInstallStatus(
    string RepoPath,
    bool IsRelease,
    bool IsCheckout,
    string? ReleaseVersion,
    string? ReleaseCommit,
    bool IsSetUp,
    bool HasSaves,
    bool HasClient,
    bool ClientDirectoryExists,
    string? ClientBuild,
    string? ClientDetectedVersion,
    long ClientBytes,
    bool ClientIsLink,
    string? ClientLayout,
    string[] SupportedBuilds,
    long? FreeBytes,
    bool SteamAvailable,
    string? SteamAccount,
    ServerOnlyStatus ServerOnly,
    IReadOnlyList<KeptClient> KeptClients,
    IReadOnlyList<ListedBuild> SteamBuilds);

/// <summary>The fields of the release setup wizard that need no interactive console.</summary>
public sealed record SetupRequest(string? AccountName = null, string? Password = null, string? RepeatPassword = null, string? ClientFolder = null);

/// <summary>What the Connect (players &amp; network) page saves.</summary>
public sealed record NetworkRequest(
    bool RemotePlayers,
    string PlayerHost,
    string GatewayHost,
    int LoginPort,
    int GatewayPort,
    int PatchPort,
    int PatchRelayPort);

public sealed record NetworkState(
    bool RemotePlayers,
    string PlayerHost,
    string GatewayHost,
    int LoginPort,
    int GatewayPort,
    int PatchPort,
    int PatchRelayPort,
    string LoginBindAddress,
    string GatewayBindAddress,
    string ConfigPath,
    string[] LocalAddresses,
    bool RelayRunning,
    int RelayListenPort,
    int RelayTargetPort,
    string? RelayError,
    bool IsRelease,
    bool IsCheckout,
    bool ServerOnly,
    bool HasPatchedClient,
    string? ClientLayout,
    string? ClientBuild,
    string[] SupportedBuilds,
    string? PackProblem,
    ServerOnlyStatus ServerOnlyInfo);

public sealed record PlayerPackResult(bool Ok, string Message, string? FilePath = null, string? FileName = null);

/// <summary>Whether the release install has the files needed to run without a game client (prepared data, keys and a
/// patched Steam-layout executable for players), imported from a machine that prepared the release with a client.</summary>
public sealed record ServerOnlyStatus(
    bool Enabled,
    bool Ready,
    bool HasGameFiles,
    bool HasClientConstants,
    bool HasLoginKeys,
    bool HasGameExe,
    bool HasPatchedExe,
    string? GameBuild,
    long GameFilesBytes,
    string[] Missing,
    string GamePatchedPath,
    string ModePath);

/// <summary>Server paths of prepared files to import for server-only mode. Only the given files are copied; keys are
/// validated by shape and never logged.</summary>
public sealed record ServerOnlyImportRequest(
    string? GameFilesZipPath = null,
    string? LoginKeysPath = null,
    string? GameExePath = null,
    string? PatchedExePath = null);

public sealed record ToolStatus(string Id, string Name, bool Ready, string? Path, string? Version, bool CanInstall, string Hint);

public sealed record ToolsStatus(string ToolsDirectory, bool CanInstall, ToolStatus[] Tools);

/// <summary>One offer in the official LocalExile-Mods or community LocalExile/Archives catalogue.</summary>
public sealed record WebModDependency(
    string Id, string Title, string RequiredVersion, string InstalledVersion,
    bool Installed, bool Enabled, bool Built, bool UpdateAvailable, bool Unavailable)
{
    public string Reason { get; init; } = "";
    public bool VersionSatisfied => RequiredVersion.Length == 0 || ModVersionConstraint.Satisfies(InstalledVersion, RequiredVersion);
    public bool Blocked => Unavailable || (Installed && !Built) || (Installed && !VersionSatisfied && !UpdateAvailable);
    public bool NeedsAction => !Blocked && (!Installed || !Enabled || UpdateAvailable);
    public bool Satisfied => Installed && Enabled && Built && VersionSatisfied;
}

public sealed record WebModRelationInfo(string Id, string Title, string Reason);

public sealed record WebModOffer(
    string Id, string Name, string Description, string Author, string Version, string Kind,
    string? InstalledVersion, bool Installed, bool Compatible, long ZipBytes, bool HasRelease)
{
    public const string OfficialSource = "official";
    public const string CommunitySource = "community";
    public const string CustomSource = "custom";
    public string Source { get; init; } = OfficialSource;
    public string Repository { get; init; } = "LocalExile/LocalExile-Mods";
    public long? Downloads { get; init; }
    public bool HasNativeClient { get; init; }
    public bool RequiresLece { get; init; }
    public bool UpdateAvailable { get; init; }
    public bool IsProject { get; init; }
    public string[] ClientVersions { get; init; } = [];
    public IReadOnlyList<ModRelease> Releases { get; init; } = [];
    public IReadOnlyList<WebModDependency> Dependencies { get; init; } = [];
    public IReadOnlyList<WebModDependency> Recommended { get; init; } = [];
    public IReadOnlyList<WebModRelationInfo> Conflicts { get; init; } = [];
    public IReadOnlyList<WebModRelationInfo> Overlaps { get; init; } = [];
    public bool IsCommunity => Source == CommunitySource;
    public bool IsCustom => Source == CustomSource;
    public bool IsThirdParty => IsCommunity || IsCustom;
    public bool CanUpdate => Installed && UpdateAvailable;
    public bool HasBlockedDependencies => Dependencies.Any(d => d.Blocked);
    public bool NeedsDependencyActions => Dependencies.Any(d => d.NeedsAction);
}

public sealed record WebModRepositoryInfo(string Selection, string? Error = null);

public sealed record WebModCatalog(IReadOnlyList<WebModOffer> Mods, string? Error, string? CommunityError = null,
    IReadOnlyList<WebModRepositoryInfo>? Repositories = null)
{
    public IReadOnlyList<WebModRepositoryInfo> CustomRepositories => Repositories ?? [];
}

sealed record WebInstallModSource(string Source, string Repository, ModPublisher Publisher, ModListing Listing,
    ModRelease Release, IReadOnlyList<ModRelease> History, bool Community);

/// <summary>Pure filtering and sorting for the mods page: source tabs, token search, downloads/author/name sorting.</summary>
public static class WebModQuery
{
    static string[] Tokens(string? search) =>
        (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static bool Matches(string haystack, string[] tokens) =>
        tokens.All(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase));

    static string OfferText(WebModOffer offer) =>
        $"{offer.Id} {offer.Name} {offer.Description} {offer.Author} {offer.Version} {offer.Kind} {offer.Source} {offer.Repository}"
        + (offer.HasNativeClient ? " lece" : "");

    public static string CustomSourceValue(string repository) => $"{WebModOffer.CustomSource}:{repository}";

    /// <summary>Filters by source and search tokens. "All" hides community rows whose ID the official repository already
    /// lists, while custom-repository rows stay separate by repository.</summary>
    public static IReadOnlyList<WebModOffer> Filter(IReadOnlyList<WebModOffer> offers, string? source, string? search, string? sort)
    {
        string selected = (source ?? "all").Trim();
        bool customSelected = selected.StartsWith(WebModOffer.CustomSource + ":", StringComparison.OrdinalIgnoreCase);
        string customRepository = customSelected ? selected[(WebModOffer.CustomSource.Length + 1)..] : "";
        if (customSelected) selected = WebModOffer.CustomSource;
        else if (!string.Equals(selected, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(selected, WebModOffer.OfficialSource, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(selected, WebModOffer.CommunitySource, StringComparison.OrdinalIgnoreCase)) selected = "all";
        else selected = selected.ToLowerInvariant();
        var officialIds = offers.Where(o => o.Source == WebModOffer.OfficialSource)
            .Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<WebModOffer> rows = offers.Where(o => selected switch
        {
            WebModOffer.OfficialSource => o.Source == WebModOffer.OfficialSource,
            WebModOffer.CommunitySource => o.Source == WebModOffer.CommunitySource,
            WebModOffer.CustomSource => o.Source == WebModOffer.CustomSource
                && (customRepository.Length == 0 || o.Repository.Equals(customRepository, StringComparison.OrdinalIgnoreCase)),
            _ => o.Source == WebModOffer.OfficialSource
                || (o.Source == WebModOffer.CommunitySource && !officialIds.Contains(o.Id))
                || o.Source == WebModOffer.CustomSource,
        });
        string[] tokens = Tokens(search);
        if (tokens.Length > 0) rows = rows.Where(o => Matches(OfferText(o), tokens));
        string sortKey = (sort ?? "name").Trim().ToLowerInvariant();
        rows = sortKey switch
        {
            "downloads" => rows.OrderByDescending(o => o.Downloads ?? -1)
                .ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id, StringComparer.Ordinal),
            "author" => rows.OrderBy(o => o.Author, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id, StringComparer.Ordinal),
            _ => rows.OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id, StringComparer.Ordinal),
        };
        return rows.ToList();
    }

    /// <summary>Enabled installed mods that depend on <paramref name="id"/> (directly or transitively).</summary>
    public static IReadOnlyList<ModEntry> EnabledDependents(IReadOnlyList<ModEntry> entries, string id) =>
        ModCompatibilityResolver.FindInstalledDependents(id, entries, enabledOnly: true);

    /// <summary>Filters installed mods by the same whitespace-separated, case-insensitive tokens.</summary>
    public static IReadOnlyList<ModEntry> FilterInstalled(IReadOnlyList<ModEntry> entries, string? search)
    {
        string[] tokens = Tokens(search);
        if (tokens.Length == 0) return entries;
        return entries.Where(entry => Matches(
            $"{entry.Id} {entry.Title} {entry.Description} {entry.Author} {entry.Version} {entry.Kind} {entry.Status} {entry.Detail}"
            + (entry.HasNativeClient ? " lece" : ""), tokens)).ToList();
    }
}

public sealed record WebPobStatus(bool Available, string? MissingReason, IReadOnlyList<PobAccountInfo> Accounts, IReadOnlyList<string> Leagues);

/// <summary>The preview result plus the raw share code/XML that was actually previewed (after fetching a sharing URL),
/// so the later import can use exactly that content instead of downloading the URL again.</summary>
public sealed record WebPobPreviewResult(bool Ok, string Message, PobPreviewResult? Preview = null, string? ResolvedInput = null);

public sealed record WebPobImportRequest(string Input, bool Strict, string AccountName, bool CreateCharacter, string CharacterName, string League);

public sealed record WebPobImportResult(bool Ok, string Message, PobApplyResult? Apply = null);

/// <summary>The web host's single owner of one LocalExile checkout. It uses only the same hooks the desktop Waypoint uses:
/// the adapter (RuntimeBridge.ps1) and the checkout's live.ps1 / release launcher.</summary>
public sealed partial class WebRuntime : IDisposable
{
    public WebOptions Options { get; }
    public WebLogHub Logs { get; }
    public AuditLog Audit { get; }
    public string RepoPath => Options.RepoPath;
    public LauncherSettings Settings { get; private set; }

    readonly RuntimeClient _client;
    readonly ModCompatibilityCoordinator _modCompatibility = new();
    IReadOnlyDictionary<string, ModListing> _latestModListings = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
    IReadOnlyDictionary<string, ModCatalogOffer> _latestModOffers = new Dictionary<string, ModCatalogOffer>(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly SemaphoreSlim _craftedStoreGate = new(1, 1);
    readonly SemaphoreSlim _crafterLanguageGate = new(1, 1);
    static readonly JsonSerializerOptions CraftedStoreJson = new() { WriteIndented = true };
    readonly object _outputLock = new();
    readonly StringBuilder _output = new();
    readonly WebSettingsStore _webSettings;
    readonly PatchRelay _relay = new();
    const int OutputLimit = 200_000;
    const int DefaultPatchRelayPort = 12996;
    readonly List<(string Name, Process Process)> _directServers = [];
    readonly SemaphoreSlim _gatewayAskGate = new(1, 1);
    readonly object _perfLock = new();
    readonly Dictionary<string, (int Pid, TimeSpan Cpu, long At)> _perfSamples = new(StringComparer.OrdinalIgnoreCase);
    readonly OperationTimings _timings = new();
    readonly Stopwatch _timingsClock = Stopwatch.StartNew();
    readonly object _timingsLock = new();
    GatewayTimingsSession? _timingsSession;
    DateTime _timingsRetryAfterUtc;
    string? _timingsFailure;
    int _timingsFailurePid;
    WebCommandCatalog? _commands;
    string _commandsStamp = "";
    LabDay? _labDay;
    string _labStamp = "";
    CrafterCatalog? _crafterCatalog;
    string _crafterStamp = "";
    volatile bool _stoppingDirectServers;
    Process? _installProcess;
    CancellationTokenSource? _activeCancel;
    bool[][]? _steamQr;
    string? _busyDetail;
    double? _busyPercent;
    long _lastProgressChanged;

    static WebRuntime()
    {
        DepotTool.Bundled ??= () => typeof(WebRuntime).Assembly.GetManifestResourceStream("Bundled/DepotDownloader.zip");
    }

    public RuntimeSnapshot? Snapshot { get; private set; }
    public string? InspectError { get; private set; }
    public string? LastFailure { get; private set; }
    public string? BusyWith { get; private set; }
    public bool IsBusy => _gate.CurrentCount == 0;

    /// <summary>A release install (LocalExile launcher and release.json).</summary>
    public bool IsRelease => LocalExileReleases.IsInstall(RepoPath);
    /// <summary>The installed LocalExile release version used for mod compatibility checks, or "?" when unknown.</summary>
    public string ServerVersion => LocalExileReleases.Installed(RepoPath)?.ToString() ?? "?";
    public bool IsServerOnly => IsRelease && File.Exists(ServerOnlyModePath);
    /// <summary>Current server-only readiness (which prepared files are present); recomputed from the checkout on each read.</summary>
    public ServerOnlyStatus ServerOnly => GetServerOnlyStatus();
    string ServerOnlyDir => Path.Combine(RepoPath, "data", "server-only");
    string ServerOnlyModePath => Path.Combine(ServerOnlyDir, "mode.json");
    string ServerOnlyGameExe => Path.Combine(ServerOnlyDir, "Game.exe");
    string ServerOnlyPatchedExe => Path.Combine(ServerOnlyDir, "Game.patched.steam.exe");
    string GameFilesPath => Path.Combine(RepoPath, "data", "game-files.zip");
    string ClientConstantsPath => Path.Combine(RepoPath, "data", "client-constants.json");
    string LoginKeysPath => Path.Combine(RepoPath, "data", "login-keys.json");
    string ToolsDirectory => Path.Combine(Options.DataDirectory, "tools");
    string ToolsPwshDirectory => Path.Combine(ToolsDirectory, "pwsh");
    string ToolsNodeDirectory => Path.Combine(ToolsDirectory, "node");
    static bool CanInstallTools => OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64;

    static void PrependPath(string directory)
    {
        string current = Environment.GetEnvironmentVariable("PATH") ?? "";
        string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar);
        if (current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(part.TrimEnd(Path.DirectorySeparatorChar), trimmed, StringComparison.Ordinal))) return;
        Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + current);
    }

    /// <summary>Makes tools installed into the panel data folder by the Tools page available to the adapter and the
    /// servers after a panel restart, without changing the user's PATH or needing root.</summary>
    void PrependInstalledTools()
    {
        if (File.Exists(Path.Combine(ToolsPwshDirectory, "pwsh"))) PrependPath(ToolsPwshDirectory);
        string nodeBin = Path.Combine(ToolsNodeDirectory, "bin");
        if (File.Exists(Path.Combine(nodeBin, "node"))) PrependPath(nodeBin);
    }
    /// <summary>A source checkout managed through live.ps1 and the adapter.</summary>
    public bool IsCheckout => WebOptions.IsCheckout(RepoPath);
    public bool HasLocalExile => IsRelease || IsCheckout;
    public string? BusyDetail
    {
        get { lock (_outputLock) return _busyDetail; }
    }

    /// <summary>False on Linux when the adapter's PowerShell 7 (pwsh) cannot be found; operations that run the adapter
    /// then return this explanation instead of a raw process-start error. Direct server-only start/stop does not need it.</summary>
    static bool PowerShellAvailable => OperatingSystem.IsWindows() || Platform.PowerShell != "pwsh";

    public static string PowerShellMissingMessage => L.Text(
        "PowerShell 7 (pwsh) was not found on PATH or in ~/.dotnet/tools. LocalExile's adapter needs it for Overview, "
        + "Accounts, Backups, Modules, Leagues and Mods. Install PowerShell 7 (for example `dotnet tool install --global PowerShell`, "
        + "or extract the official linux-x64 PowerShell build into a folder on PATH), then restart Waypoint.Web. "
        + "Server-only Start/Stop and Install & setup work without it.");
    public double? BusyPercent
    {
        get { lock (_outputLock) return _busyPercent; }
    }
    public bool CanCancel => Volatile.Read(ref _activeCancel) is not null;
    /// <summary>The newest Steam sign-in QR, row by row (true is a dark square), while waiting for sign-in.</summary>
    public bool[][]? SteamQr => Volatile.Read(ref _steamQr);
    public string? SteamAccount => _webSettings.SteamAccount;
    public WebMapLayers MapLayers => _webSettings.MapLayers;
    public void SaveMapLayers(WebMapLayers layers) => _webSettings.SaveMapLayers(layers);

    public event Action? Changed;
    public event Action? ModCompatibilityChanged;
    public event Action<string>? Output;

    public WebRuntime(WebOptions options, AuditLog audit)
    {
        Options = options;
        Audit = audit;
        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.RepoPath);
        SettingsStore.DataDirectory = Path.Combine(options.DataDirectory, "data");
        SettingsStore.BackupsDirectory = Path.Combine(options.DataDirectory, "backups");
        Directory.CreateDirectory(SettingsStore.DataDirectory);
        Directory.CreateDirectory(SettingsStore.BackupsDirectory);
        _webSettings = new WebSettingsStore(options.DataDirectory);
        _bugReports = BugReportStore.ForRoot(options.RepoPath);
        L.Current.SetLanguage(L.Supported(_webSettings.Language) ?? "en");
        PrependInstalledTools();
        try
        {
            if (_webSettings.RemotePlayers == true)
                _relay.Apply(true, _webSettings.PatchRelayPort ?? DefaultPatchRelayPort, LocalExileConfig.Read(options.RepoPath).PatchPort);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A relay that cannot start is reported on the Connect page and never prevents the panel from starting.
        }
        GitHubTokenStore.CaptureEnvironmentToken();
        Directory.SetCurrentDirectory(options.RepoPath);
        if (OperatingSystem.IsWindows()) Platform.UseWindowsPowerShellModules();
        RuntimeClient.RegisterCurrentProcessHelper();
        Logs = new WebLogHub(options.RepoPath, options.DataDirectory);
        _client = new RuntimeClient(BridgeScripts.Extract());
        _modCompatibility.Changed += _ => ModCompatibilityChanged?.Invoke();
        var launch = _webSettings.LaunchSettings;
        Settings = new LauncherSettings(RepositoryPath: options.RepoPath, UseLocalProfile: launch.UseLocalProfile,
            AutomaticBackups: launch.AutomaticBackups, HotReload: launch.HotReload, Language: "en",
            CaptureAreaLayouts: launch.CaptureAreaLayouts);
    }

    public string OperationOutput
    {
        get { lock (_outputLock) return _output.ToString(); }
    }

    void AppendOutput(string line)
    {
        if (line.Length == 0) return;
        lock (_outputLock)
        {
            if (_output.Length + line.Length + 1 > OutputLimit) _output.Remove(0, _output.Length - OutputLimit / 2);
            _output.AppendLine(line);
        }
        Logs.Write(line);
        Output?.Invoke(line);
    }

    internal async Task<bool> EnterAsync(string name)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return false;
        BusyWith = name;
        Changed?.Invoke();
        return true;
    }

    internal void Leave()
    {
        BusyWith = null;
        lock (_outputLock)
        {
            _busyDetail = null;
            _busyPercent = null;
        }
        Volatile.Write(ref _steamQr, null);
        _gate.Release();
        Changed?.Invoke();
    }

    void SetProgress(string? detail, double? percent = null, bool force = false)
    {
        lock (_outputLock)
        {
            _busyDetail = detail;
            _busyPercent = percent;
        }
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastProgressChanged);
        if (!force && now - last < 150) return;
        if (Interlocked.CompareExchange(ref _lastProgressChanged, now, last) != last && !force) return;
        Changed?.Invoke();
    }

    public string Language => L.Current.Language;

    /// <summary>Changes the panel's interface language (one of <c>L.Languages</c>) and remembers it in web-settings.json.
    /// English is the fallback for anything without a translation yet; callers reload the page so every rendered string
    /// is rebuilt in the selected culture.</summary>
    public bool SetLanguage(string? tag)
    {
        string? selected = L.Supported(tag);
        if (selected is null) return false;
        _webSettings.Language = selected;
        L.Current.SetLanguage(selected);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Stops the running cancellable operation (release download, client download, setup, Steam sign-in).</summary>
    public void CancelCurrent()
    {
        var cancel = Volatile.Read(ref _activeCancel);
        if (cancel is null || cancel.IsCancellationRequested) return;
        AppendOutput("Stop requested…");
        try { cancel.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    static HttpClient CreateHttpClient() => GitHubHttp.CreateClient("Waypoint-Web", TimeSpan.FromSeconds(30));

    async Task<WebOperationResult?> StageAndRun(string action, string title, JsonObject payload, ModRequest? baseRequest = null,
        string? fileHint = null, CancellationToken cancellation = default, string? actor = null, string? displayTitle = null)
    {
        string folder = Path.Combine(SettingsStore.DataDirectory, "mod-downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, fileHint ?? "values.json");
        try
        {
            await File.WriteAllTextAsync(file, payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellation).ConfigureAwait(false);
            var request = baseRequest is null
                ? new ModRequest(Staged: file)
                : baseRequest with { Staged = file };
            return await OperateAsync(action, title, mod: request, cancellation: cancellation, actor: actor, displayTitle: displayTitle).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task<WebOperationResult?> SaveContentSettingsAsync(string id, string kind, JsonObject values, string expectedHash,
        CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SaveContentSettings", "Save settings", values,
            new ModRequest(Id: id, Target: kind == "modules" ? "Modules" : "Leagues", ExpectedHash: expectedHash), cancellation: cancellation, actor: actor,
            displayTitle: L.Text("Save settings"));

    public Task<WebOperationResult?> SaveModSettingsAsync(string id, JsonObject values, string expectedHash, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SaveModSettings", "Save mod settings", values,
            new ModRequest(Id: id, ExpectedHash: expectedHash), fileHint: id + ".json", cancellation: cancellation, actor: actor,
            displayTitle: L.Text("Save mod settings"));

    public Task<WebOperationResult?> SaveLeagueModulesAsync(JsonObject request, string expectedHash, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SaveLeagueModules", "Save league choices", request, new ModRequest(ExpectedHash: expectedHash), cancellation: cancellation, actor: actor,
            displayTitle: L.Text("Save league choices"));

    public Task<WebOperationResult?> CreateLeagueAsync(JsonObject request, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("CreateLeague", "Create league", request, cancellation: cancellation, actor: actor,
            displayTitle: L.Text("Create league"));

    public Task<WebOperationResult?> SetLeagueVisibilityAsync(JsonObject request, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SetLeagueVisibility", "Save league visibility", request, cancellation: cancellation, actor: actor,
            displayTitle: L.Text("Save league visibility"));

    public async Task<WebOperationResult?> ToggleModAsync(string id, bool enabled, CancellationToken cancellation = default, string? actor = null)
    {
        if (!ModCatalog.ValidId(id)) return new(false, L.Text("Unsupported mod ID."), Snapshot);
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string action = enabled ? "EnableMod" : "DisableMod";
        string title = enabled ? "Enable mod" : "Disable mod";
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            if (Snapshot is null)
            {
                var inspection = await InspectWithinGateAsync(cancellation).ConfigureAwait(false);
                if (!inspection.Ok || inspection.Snapshot is null)
                    return new(false, L.Text("Could not read the folder status: {0}", inspection.Error ?? ""), Snapshot);
            }
            var installed = ModCatalog.Read(Snapshot!);
            var byId = installed.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            if (!enabled)
            {
                if (!byId.ContainsKey(id)) return new(false, L.Text("Mod {0} is not installed.", id), Snapshot);
                ids.AddRange(ModCompatibilityResolver.FindInstalledDependents(id, installed, enabledOnly: true).Select(e => e.Id));
                ids.Add(id);
            }
            else
            {
                if (!byId.TryGetValue(id, out var target)) return new(false, L.Text("Mod {0} is not installed.", id), Snapshot);
                IReadOnlySet<string> modules = ModCatalog.ModuleIds(RepoPath) is { Count: > 0 } found
                    ? found
                    : new HashSet<string>(StringComparer.Ordinal) { "Game" };
                var missing = new List<string>();
                var toEnable = new List<string>();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
                void Collect(ModEntry entry)
                {
                    foreach (string depId in entry.Depends ?? [])
                    {
                        if (modules.Contains(depId) || visited.Contains(depId)) continue;
                        if (!byId.TryGetValue(depId, out var dep))
                        {
                            missing.Add(depId);
                            continue;
                        }
                        if (entry.DependencyVersions.TryGetValue(depId, out string? required)
                            && !ModVersionConstraint.Satisfies(dep.Version, required))
                            missing.Add($"{dep.DisplayTitle} ({required})");
                        else if (dep.Fingerprint.Length == 0)
                            missing.Add(dep.DisplayTitle);
                        else
                        {
                            visited.Add(depId);
                            Collect(dep);
                            if (!dep.Enabled && !toEnable.Contains(depId, StringComparer.OrdinalIgnoreCase)) toEnable.Add(depId);
                        }
                    }
                }
                Collect(target);
                if (missing.Count > 0)
                    return new(false, L.Text("Missing or inactive required dependencies: {0}", string.Join(", ", missing)), Snapshot);
                ids.AddRange(toEnable);
                ids.Add(id);
            }
            WebOperationResult? last = null;
            foreach (string itemId in ids)
            {
                var result = await _client.RunAsync(Settings, action, log: AppendOutput, cancellation: cancellation,
                    mod: new ModRequest(Id: itemId)).ConfigureAwait(false);
                if (result.Snapshot is not null) Snapshot = result.Snapshot;
                LastFailure = result.Ok ? null : result.Message;
                string detail = itemId == id ? itemId
                    : enabled ? $"{itemId} (required by {id})" : $"{itemId} (dependent of {id})";
                Audit.Write(user, null, action, result.Ok ? "ok" : "failed", detail);
                AppendOutput(result.Ok
                    ? (enabled ? $"Mod {itemId} enabled." : $"Mod {itemId} disabled.")
                    : $"Mod {itemId} {(enabled ? "enable" : "disable")} failed: {result.Message}");
                last = new(result.Ok, result.Message, result.Snapshot, Cancelled: result.Cancelled);
                if (!result.Ok) break;
            }
            if (last is null) return new(false, L.Text("Another operation is running."), Snapshot);
            return new(last.Ok, last.Ok ? (enabled ? L.Text("Mod enabled.") : L.Text("Mod disabled.")) : last.Message, Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            Audit.Write(user, null, action, "failed", id);
            AppendOutput($"{title} failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    public Task<WebOperationResult?> BuildModAsync(string id, string project, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("BuildMod", "Build mod", new ModRequest(Id: id, Project: project), cancellation: cancellation, actor: actor, displayTitle: L.Text("Build mod"));

    public Task<WebOperationResult?> BuildAllModsAsync(CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("BuildMods", "Build all mods", cancellation: cancellation, actor: actor, displayTitle: L.Text("Build all mods"));

    public Task<WebOperationResult?> ReloadModAsync(string id, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("ReloadMod", "Reload mod", new ModRequest(Id: id), cancellation: cancellation, actor: actor, displayTitle: L.Text("Reload mod"));

    /// <summary>Third-party mod repositories the administrator added, parsed and deduplicated by source cache key.</summary>
    public IReadOnlyList<ModSource> CustomModRepositories => ConfiguredCustomSources();

    IReadOnlyList<ModSource> ConfiguredCustomSources() =>
        [.. _webSettings.ModRepositories.Select(ModSource.Parse).OfType<ModSource>()
            .Where(source => !source.IsOfficial && !source.IsCommunityCatalogue)
            .DistinctBy(source => source.CacheKey)];

    /// <summary>Adds a custom GitHub mod repository by "owner/name" or a github.com URL (optionally /tree/branch).
    /// Stores only the canonical selection in panel preferences; mods installed from it keep their separate trust confirmation.</summary>
    public WebOperationResult AddModRepository(string input, string? actor = null)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        var parsed = ModSource.Parse(input);
        if (parsed is null)
            return new(false, L.Text("That is not a GitHub repository: use github.com/owner/name or owner/name."), Snapshot);
        bool duplicate = ConfiguredCustomSources().Any(source => source.CacheKey.Equals(parsed.CacheKey, StringComparison.OrdinalIgnoreCase))
            || parsed.CacheKey.Equals(ModSource.Official.CacheKey, StringComparison.OrdinalIgnoreCase)
            || parsed.CacheKey.Equals(ModSource.Community.CacheKey, StringComparison.OrdinalIgnoreCase);
        if (duplicate) return new(false, L.Text("{0} is already in the list.", parsed.Selection), Snapshot);
        _webSettings.SetModRepositories([.. _webSettings.ModRepositories, parsed.Selection]);
        Audit.Write(user, null, "mod:repository-add", "ok", parsed.Selection);
        Changed?.Invoke();
        return new(true, L.Text("Repository {0} added.", parsed.Selection), Snapshot);
    }

    /// <summary>Removes a custom mod repository from preferences; installed mods and their files stay.</summary>
    public WebOperationResult RemoveModRepository(string selection, string? actor = null)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        var parsed = ModSource.Parse(selection);
        if (parsed is null)
            return new(false, L.Text("That is not a GitHub repository: use github.com/owner/name or owner/name."), Snapshot);
        var before = _webSettings.ModRepositories;
        var remaining = before.Where(value => ModSource.Parse(value) is not { } source
            || !source.CacheKey.Equals(parsed.CacheKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Length == before.Count)
            return new(false, L.Text("{0} is not in the list.", parsed.Selection), Snapshot);
        _webSettings.SetModRepositories(remaining);
        Audit.Write(user, null, "mod:repository-remove", "ok", parsed.Selection);
        Changed?.Invoke();
        return new(true, L.Text("Repository {0} removed.", parsed.Selection), Snapshot);
    }

    /// <summary>The official LocalExile-Mods, community LocalExile/Archives and configured custom mod catalogues with the
    /// installed state for this checkout. Read-only and safe while servers run; each source's error is returned
    /// separately so one failed source does not hide the other's mods.</summary>
    public async Task<WebModCatalog> ModCatalogAsync(CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new([], L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        try
        {
            if (Snapshot is null && !IsBusy) await RefreshAsync(cancellation).ConfigureAwait(false);
            ModEntry[] installed = Snapshot is { } snapshot ? ModCatalog.Read(snapshot) : [];
            var serverVersion = LocalExileReleases.Installed(RepoPath);
            var installedById = installed.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var offers = new List<WebModOffer>();
            var catalogOffers = new Dictionary<string, ModCatalogOffer>(StringComparer.OrdinalIgnoreCase);
            var listingsById = new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
            string? officialError = null;
            string? communityError = null;
            using var http = CreateToolHttpClient();
            try
            {
                var view = await ModRepository.ReadAsync(http, ModSource.Official, tryStaticReleaseIndex: true, cancellation).ConfigureAwait(false);
                if (view.Publisher is not { Official: true })
                    officialError = L.Text("The official mod catalog could not be verified.");
                else
                {
                    foreach (var listing in view.Mods.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Id, StringComparer.Ordinal))
                    {
                        var history = view.History.GetValueOrDefault(listing.Id);
                        var release = history is { Count: > 0 } ? history[0] : null;
                        installedById.TryGetValue(listing.Id, out var entry);
                        listingsById.TryAdd(listing.Id, listing);
                        offers.Add(CreateModOffer(listing, release, entry, serverVersion, WebModOffer.OfficialSource,
                            ModSource.Official.Key, view.TotalDownloads(listing.Id) ?? release?.DownloadCount)
                            with { Releases = history ?? [] });
                        string[] versions = [.. (history ?? []).Select(r => r.Version.ToString())
                            .Prepend(release?.Version.ToString() ?? listing.Version)
                            .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase)];
                        catalogOffers.TryAdd(listing.Id, new ModCatalogOffer(listing, versions.FirstOrDefault() ?? listing.Version,
                            CanInstall: true, CanUpdate: true, AvailableVersions: versions.Length > 0 ? versions : [listing.Version]));
                    }
                    if (view.ReleasesError is { Length: > 0 } warning)
                        officialError = L.Text("Some mod releases could not be read: {0}", warning);
                }
            }
            catch (Exception e) when (CatalogReadError(e))
            {
                officialError = L.Text("Could not read the official mod catalog: {0}", e.Message);
            }
            try
            {
                var fetched = await CommunityCatalogue.FetchAsync(http, stop: cancellation).ConfigureAwait(false);
                if (fetched is null)
                    communityError = L.Text("The community catalogue has not been published yet.");
                else
                {
                    foreach (var mod in fetched.Value.Catalogue.Mods
                        .OrderBy(m => m.Listing.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(m => m.Listing.Id, StringComparer.Ordinal)
                        .ThenBy(m => m.Source.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        installedById.TryGetValue(mod.Listing.Id, out var entry);
                        listingsById.TryAdd(mod.Listing.Id, mod.Listing);
                        var communityRelease = mod.ToRelease();
                        offers.Add(CreateModOffer(mod.Listing, communityRelease, entry, serverVersion,
                            WebModOffer.CommunitySource, mod.Source.Key, mod.DownloadCount)
                            with { Releases = [communityRelease] });
                        string[] versions = string.IsNullOrWhiteSpace(mod.Listing.Version) ? [] : [mod.Listing.Version];
                        catalogOffers.TryAdd(mod.Listing.Id, new ModCatalogOffer(mod.Listing, mod.Listing.Version,
                            CanInstall: true, CanUpdate: true, AvailableVersions: versions));
                    }
                }
            }
            catch (Exception e) when (CatalogReadError(e))
            {
                communityError = L.Text("Could not read the community mod catalog: {0}", e.Message);
            }
            var customRepositories = new List<WebModRepositoryInfo>();
            foreach (var source in ConfiguredCustomSources())
            {
                try
                {
                    var view = await ModRepository.ReadAsync(http, source, tryStaticReleaseIndex: true, cancellation).ConfigureAwait(false);
                    if (view.Publisher is not { } publisher)
                    {
                        customRepositories.Add(new(source.Selection, L.Text("The repository {0} could not be verified.", source.Selection)));
                        continue;
                    }
                    foreach (var listing in view.Mods.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(m => m.Id, StringComparer.Ordinal))
                    {
                        var history = view.History.GetValueOrDefault(listing.Id);
                        var release = history is { Count: > 0 } ? history[0] : null;
                        installedById.TryGetValue(listing.Id, out var entry);
                        listingsById.TryAdd(listing.Id, listing);
                        offers.Add(CreateModOffer(listing, release, entry, serverVersion, WebModOffer.CustomSource,
                            source.Selection, view.TotalDownloads(listing.Id) ?? release?.DownloadCount)
                            with { Releases = history ?? [] });
                        string[] versions = [.. (history ?? []).Select(r => r.Version.ToString())
                            .Prepend(release?.Version.ToString() ?? listing.Version)
                            .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase)];
                        catalogOffers.TryAdd(listing.Id, new ModCatalogOffer(listing, versions.FirstOrDefault() ?? listing.Version,
                            CanInstall: true, CanUpdate: true, AvailableVersions: versions.Length > 0 ? versions : [listing.Version]));
                    }
                    customRepositories.Add(new(source.Selection, view.ReleasesError is { Length: > 0 } warning
                        ? L.Text("Some mod releases could not be read: {0}", warning) : null));
                }
                catch (Exception e) when (CatalogReadError(e))
                {
                    customRepositories.Add(new(source.Selection, L.Text("Could not read repository {0}: {1}", source.Selection, e.Message)));
                }
            }
            _latestModListings = listingsById;
            _latestModOffers = catalogOffers;
            IReadOnlySet<string> modules = ModCatalog.ModuleIds(RepoPath) is { Count: > 0 } found
                ? found
                : new HashSet<string>(StringComparer.Ordinal) { "Game" };
            for (int i = 0; i < offers.Count; i++)
            {
                bool targetDisabled = offers[i].Installed
                    && installedById.TryGetValue(offers[i].Id, out var own) && !own.Enabled;
                var plan = ModCompatibilityResolver.BuildInstallPlan(offers[i].Id, installed, catalogOffers, modules, targetDisabled);
                offers[i] = offers[i] with
                {
                    Dependencies = [.. plan.Report.Required.Select(r => new WebModDependency(
                        r.Id, r.Title, r.RequiredVersion, r.InstalledVersion,
                        Installed: r.Status is ModRelationStatus.Installed or ModRelationStatus.UpdateAvailable or ModRelationStatus.VersionUnavailable,
                        Enabled: r.IsEnabled,
                        Built: r.IsBuilt,
                        UpdateAvailable: r.Status == ModRelationStatus.UpdateAvailable,
                        Unavailable: r.Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable)
                        { Reason = r.Reason })],
                    Recommended = [.. plan.Report.Recommended.Select(r => new WebModDependency(
                        r.Id, r.Title, r.RequiredVersion, r.InstalledVersion,
                        Installed: r.Status is ModRelationStatus.Installed or ModRelationStatus.UpdateAvailable or ModRelationStatus.VersionUnavailable,
                        Enabled: r.IsEnabled,
                        Built: r.IsBuilt,
                        UpdateAvailable: r.Status == ModRelationStatus.UpdateAvailable,
                        Unavailable: r.Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable)
                        { Reason = r.Reason })],
                    Conflicts = [.. plan.ActiveConflicts.Select(r => new WebModRelationInfo(r.Id, r.Title, r.Reason))],
                    Overlaps = [.. plan.ActiveOverlaps.Select(r => new WebModRelationInfo(r.Id, r.Title, r.Reason))],
                };
            }
            return new(offers, officialError, communityError, customRepositories);
        }
        catch (Exception e) when (CatalogReadError(e))
        {
            return new([], L.Text("Could not read the official mod catalog: {0}", e.Message));
        }
    }

    /// <summary>Latest static loadout compatibility report for this checkout, if one has been computed.</summary>
    public ModLoadoutCheckReport? ModCompatibilityReport => _modCompatibility.CurrentForRoot(Snapshot?.Root ?? RepoPath);
    public bool ModCompatibilityChecking => _modCompatibility.IsChecking;

    /// <summary>Runs the shared static loadout compatibility checks (server/client ABI, cross-mod conflicts,
    /// client/LECE version ranges), plus the optional Gateway script dry-run when supported.</summary>
    public Task<ModLoadoutCheckReport?> CheckModCompatibilityAsync(bool force = false)
    {
        if (Snapshot is not { ModEnvironment: { Supported: true } } snapshot)
            return Task.FromResult<ModLoadoutCheckReport?>(null);
        var environment = snapshot.ModEnvironment!;
        ModEntry[] entries;
        try { entries = ModCatalog.Read(snapshot); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or ArgumentException)
        {
            return Task.FromResult<ModLoadoutCheckReport?>(null);
        }
        IReadOnlySet<string> modules = ModCatalog.ModuleIds(RepoPath) is { Count: > 0 } found
            ? found
            : new HashSet<string>(StringComparer.Ordinal) { "Game" };
        string? clientVersion = LocalExileReleases.Installed(RepoPath)?.ToString();
        return force
            ? _modCompatibility.ForceRecheck(snapshot.Root, entries, environment.Folder, clientVersion, _latestModListings, modules)
            : _modCompatibility.RequestCheck(snapshot.Root, entries, environment.Folder, clientVersion, _latestModListings, modules);
    }

    /// <summary>Declared required/recommended/used-by/incompatibility/overlap relationships for one mod, resolved
    /// against installed mods and the most recently read catalog metadata.</summary>
    public ModCompatibilityReport ModRelationships(string id)
    {
        var empty = new ModCompatibilityReport(id, [], [], [], []);
        if (!ModCatalog.ValidId(id) || Snapshot is not { ModEnvironment: { Supported: true } } snapshot) return empty;
        try
        {
            var entries = ModCatalog.Read(snapshot);
            IReadOnlySet<string> modules = ModCatalog.ModuleIds(RepoPath) is { Count: > 0 } found
                ? found
                : new HashSet<string>(StringComparer.Ordinal) { "Game" };
            return ModCompatibilityResolver.Resolve(id, entries, _latestModOffers, modules, preferInstalled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or ArgumentException)
        {
            return empty;
        }
    }

    /// <summary>Chat commands declared by an installed mod and/or the most recently read catalog listing.</summary>
    public IReadOnlyList<ModCommand> ModCommandsFor(ModEntry entry)
    {
        _latestModListings.TryGetValue(entry.Id, out var listing);
        return ModCommandParser.Combine(entry.Commands, listing?.Commands);
    }

    /// <summary>CHANGELOG.md for a mod from its installed folder or, for official/custom catalog sources, its repository.</summary>
    public async Task<string> ModChangelogMarkdownAsync(string id, string source, string repository, string? installedFolder = null)
    {
        string local = ModCatalog.Changelog(installedFolder ?? "");
        if (local.Length > 0) return local;
        if (!_latestModListings.TryGetValue(id, out var listing)) return "";
        ModSource? resolved = source switch
        {
            WebModOffer.OfficialSource => ModSource.Official,
            WebModOffer.CustomSource => ModSource.Parse(repository),
            _ => null,
        };
        if (resolved is null) return "";
        using var http = CreateToolHttpClient();
        return await ModRepository.ChangelogAsync(http, resolved, listing).ConfigureAwait(false);
    }

    static bool CatalogReadError(Exception e) =>
        e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidDataException
            or InvalidOperationException or UnauthorizedAccessException or ArgumentException;

    static WebModOffer CreateModOffer(ModListing listing, ModRelease? release, ModEntry? installed, ReleaseVersion? serverVersion,
        string source, string repository, long? downloads)
    {
        ReleaseVersion? offered = OfferVersion(listing.Version, release);
        bool update = installed is not null && ReleaseVersion.Parse(installed.Version) is { } current
            && offered is not null && offered.IsNewerThan(current);
        return new(listing.Id, listing.Name, listing.Description, listing.Author, offered?.ToString() ?? listing.Version, listing.Kind,
            installed?.Version, installed is not null, ClientCompatibility.Fits(listing.ClientVersions, serverVersion),
            release?.ZipBytes ?? 0, release is not null)
        {
            Source = source,
            Repository = repository,
            Downloads = downloads,
            HasNativeClient = listing.HasNativeClient,
            RequiresLece = listing.NativeClient?.Required == true,
            UpdateAvailable = update,
            IsProject = listing.IsProject,
            ClientVersions = listing.ClientVersions?.ToArray() ?? [],
        };
    }

    static ReleaseVersion? OfferVersion(string listingVersion, ModRelease? release) =>
        release?.Version ?? ReleaseVersion.Parse(listingVersion);

    public Task<WebOperationResult?> InstallOfficialModAsync(string id, string? actor = null, CancellationToken cancellation = default) =>
        InstallCatalogModAsync(WebModOffer.OfficialSource, id, ModSource.Official.Key, actor, cancellation);

    /// <summary>Downloads the newest release of an official LocalExile-Mods or community LocalExile/Archives mod into
    /// the panel's staging folder (SHA-256 checked by <see cref="ModRepository.DownloadReleaseAsync"/>) and hands it to
    /// the adapter's InstallMod. A fresh mod is installed; an older installed release is updated in place (recording its
    /// update source first when the installed copy has no verified origin). Required dependencies are installed, updated
    /// and enabled first; the same compatibility, dependency and community-payload checks as desktop Waypoint apply.</summary>
    public async Task<WebOperationResult?> InstallCatalogModAsync(string source, string id, string? repository = null,
        string? actor = null, CancellationToken cancellation = default, bool allowIncompatible = false,
        IReadOnlyList<string>? optionalIds = null, bool disableConflicts = false)
    {
        bool community = string.Equals(source, WebModOffer.CommunitySource, StringComparison.OrdinalIgnoreCase);
        bool custom = string.Equals(source, WebModOffer.CustomSource, StringComparison.OrdinalIgnoreCase);
        if (!community && !custom && !string.Equals(source, WebModOffer.OfficialSource, StringComparison.OrdinalIgnoreCase))
            return new(false, L.Text("Unsupported mod source."), Snapshot);
        if (!ModCatalog.ValidId(id)) return new(false, L.Text("Unsupported mod ID."), Snapshot);
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(L.Text("Install mod {0}", id)).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        string sourceName = custom ? WebModOffer.CustomSource : community ? WebModOffer.CommunitySource : WebModOffer.OfficialSource;
        string repositoryName = repository ?? (community || custom ? "" : ModSource.Official.Key);
        string auditAction = "mod:install";
        try
        {
            if (Snapshot is null)
            {
                var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
                if (!inspection.Ok)
                    return new(false, L.Text("Could not read the folder status: {0}", inspection.Error ?? ""), Snapshot);
            }
            if (Snapshot?.ModEnvironment is not { Supported: true })
                return new(false, L.Text("This LocalExile revision does not support mods."), Snapshot);
            var installed = ModCatalog.Read(Snapshot);
            var existing = installed.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            bool targetIsDisabledUpdate = existing is { Enabled: false };
            if (existing is not null) auditAction = "mod:update";
            AppendOutput($"> {(existing is null ? "Install" : "Update")} mod {id} ({sourceName})");
            var serverVersion = LocalExileReleases.Installed(RepoPath);
            IReadOnlySet<string> modules = ModCatalog.ModuleIds(RepoPath) is { Count: > 0 } found
                ? found
                : new HashSet<string>(StringComparer.Ordinal) { "Game" };
            using var http = CreateToolHttpClient();
            var officialSources = new Dictionary<string, WebInstallModSource>(StringComparer.OrdinalIgnoreCase);
            var communitySources = new Dictionary<string, WebInstallModSource>(StringComparer.OrdinalIgnoreCase);
            var customSources = new List<WebInstallModSource>();
            var loadedCustomSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WebInstallModSource? target = null;
            string? officialLoadError = null, communityLoadError = null;
            bool officialLoaded = false, communityLoaded = false, customLoaded = false;

            void AddOfficial(ModRepositoryView view, string? wantedId)
            {
                if (view.Publisher is not { } publisher) return;
                foreach (var listing in view.Mods)
                {
                    var history = view.History.GetValueOrDefault(listing.Id) ?? [];
                    if (history.Count == 0) continue;
                    officialSources.TryAdd(listing.Id, new(WebModOffer.OfficialSource, ModSource.Official.Key,
                        publisher, listing, history[0], history, false));
                }
            }
            void AddCommunity(CommunityCatalogue catalogue)
            {
                foreach (var mod in catalogue.Mods)
                {
                    var release = mod.ToRelease();
                    communitySources.TryAdd(mod.Listing.Id, new(WebModOffer.CommunitySource, mod.Source.Key,
                        mod.ToPublisher(), mod.Listing, release, [release], true));
                }
            }
            void AddCustom(ModSource configured, ModRepositoryView view)
            {
                if (view.Publisher is not { } publisher) return;
                foreach (var listing in view.Mods)
                {
                    var history = view.History.GetValueOrDefault(listing.Id) ?? [];
                    if (history.Count == 0) continue;
                    customSources.Add(new(WebModOffer.CustomSource, configured.Selection, publisher,
                        listing, history[0], history, true));
                }
            }
            async Task LoadCustomAsync()
            {
                if (customLoaded) return;
                customLoaded = true;
                foreach (var configured in ConfiguredCustomSources())
                {
                    if (!loadedCustomSources.Add(configured.CacheKey)) continue;
                    SetProgress(L.Text("Reading repository {0}…", configured.Selection), null, force: true);
                    try
                    {
                        var view = await ModRepository.ReadAsync(http, configured, tryStaticReleaseIndex: true, abort.Token).ConfigureAwait(false);
                        if (view.Publisher is not { } publisher || publisher.Official) continue;
                        AddCustom(configured, view);
                    }
                    catch (Exception e) when (CatalogReadError(e))
                    {
                        AppendOutput($"Could not read repository {configured.Selection}: {e.Message}");
                    }
                }
            }
            async Task LoadOfficialAsync()
            {
                if (officialLoaded) return;
                officialLoaded = true;
                SetProgress(L.Text("Reading the official mod catalog…"), null, force: true);
                try
                {
                    var view = await ModRepository.ReadAsync(http, ModSource.Official, tryStaticReleaseIndex: true, abort.Token).ConfigureAwait(false);
                    if (view.Publisher is not { Official: true })
                    {
                        officialLoadError = L.Text("The official mod catalog could not be verified.");
                        return;
                    }
                    AddOfficial(view, id);
                }
                catch (Exception e) when (CatalogReadError(e))
                {
                    officialLoadError = L.Text("Could not read the official mod catalog: {0}", e.Message);
                }
            }
            async Task LoadCommunityAsync()
            {
                if (communityLoaded) return;
                communityLoaded = true;
                SetProgress(L.Text("Reading the community mod catalog…"), null, force: true);
                try
                {
                    var fetched = await CommunityCatalogue.FetchAsync(http, stop: abort.Token).ConfigureAwait(false);
                    if (fetched is null)
                    {
                        communityLoadError = L.Text("The community catalogue has not been published yet.");
                        return;
                    }
                    AddCommunity(fetched.Value.Catalogue);
                }
                catch (Exception e) when (CatalogReadError(e))
                {
                    communityLoadError = L.Text("Could not read the community mod catalog: {0}", e.Message);
                }
            }
            if (community)
            {
                SetProgress(L.Text("Reading the community mod catalog…"), null, force: true);
                var fetched = await CommunityCatalogue.FetchAsync(http, stop: abort.Token).ConfigureAwait(false);
                if (fetched is null)
                    return new(false, L.Text("The community catalogue has not been published yet."), Snapshot);
                communityLoaded = true;
                AddCommunity(fetched.Value.Catalogue);
                string wantedRepository = (repository ?? "").Trim();
                var candidates = fetched.Value.Catalogue.Mods.Where(m =>
                    m.Listing.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
                    && (wantedRepository.Length == 0 || m.Source.Key.Equals(wantedRepository, StringComparison.OrdinalIgnoreCase))).ToList();
                if (candidates.Count == 0)
                    return new(false, L.Text("Mod {0} was not found in the community catalog.", id), Snapshot);
                if (candidates.Count > 1)
                    return new(false, L.Text("More than one community mod matches {0}. Refresh the catalog and try again.", id), Snapshot);
                var candidate = candidates[0];
                repositoryName = candidate.Source.Key;
                var candidateRelease = candidate.ToRelease();
                target = new WebInstallModSource(WebModOffer.CommunitySource, candidate.Source.Key,
                    candidate.ToPublisher(), candidate.Listing, candidateRelease, [candidateRelease], true);
            }
            else if (custom)
            {
                var parsedRepository = ModSource.Parse(repository ?? "");
                if (parsedRepository is null)
                    return new(false, L.Text("Choose the repository for this mod."), Snapshot);
                var configured = ConfiguredCustomSources()
                    .FirstOrDefault(item => item.CacheKey.Equals(parsedRepository.CacheKey, StringComparison.OrdinalIgnoreCase));
                if (configured is null)
                    return new(false, L.Text("Repository {0} is not in the configured repositories.", parsedRepository.Selection), Snapshot);
                SetProgress(L.Text("Reading repository {0}…", configured.Selection), null, force: true);
                var view = await ModRepository.ReadAsync(http, configured, tryStaticReleaseIndex: true, abort.Token).ConfigureAwait(false);
                if (view.Publisher is not { } publisher || publisher.Official)
                    return new(false, L.Text("The repository {0} could not be verified.", configured.Selection), Snapshot);
                loadedCustomSources.Add(configured.CacheKey);
                AddCustom(configured, view);
                repositoryName = configured.Selection;
                bool listed = view.Mods.Any(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                target = customSources.FirstOrDefault(item =>
                    item.Repository.Equals(configured.Selection, StringComparison.OrdinalIgnoreCase)
                    && item.Listing.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (target is null)
                    return new(false, listed
                        ? L.Text("Mod {0} has no published release to install.", id)
                        : L.Text("Mod {0} was not found in repository {1}.", id, configured.Selection), Snapshot);
            }
            else
            {
                SetProgress(L.Text("Reading the official mod catalog…"), null, force: true);
                var view = await ModRepository.ReadAsync(http, ModSource.Official, tryStaticReleaseIndex: true, abort.Token).ConfigureAwait(false);
                if (view.Publisher is not { Official: true })
                    return new(false, L.Text("The official mod catalog could not be verified."), Snapshot);
                officialLoaded = true;
                AddOfficial(view, id);
                var officialListing = view.Mods.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (officialListing is null)
                    return new(false, L.Text("Mod {0} was not found in the official mod catalog.", id), Snapshot);
                if (!officialSources.TryGetValue(id, out target))
                    return new(false, L.Text("Mod {0} has no published release to install.", id), Snapshot);
                repositoryName = ModSource.Official.Key;
            }
            if (target is null)
                return new(false, L.Text("Mod {0} was not found in the mod catalog.", id), Snapshot);
            if (existing is not null)
            {
                if (ReleaseVersion.Parse(existing.Version) is not { } installedVersion)
                    return new(false, L.Text("Cannot update {0}: its installed version ({1}) is not recognised.", existing.Title, existing.Version), Snapshot);
                if (target.Release.Version.IsNewerThan(installedVersion))
                    auditAction = "mod:update";
                else if (installedVersion.IsNewerThan(target.Release.Version))
                    return new(false, L.Text("The installed version of {0} ({1}) is newer than the catalog release ({2}).", existing.Title, existing.Version, target.Release.Version), Snapshot);
                else
                    return new(true, L.Text("{0} is up to date.", existing.Title), Snapshot);
            }

            Dictionary<string, ModCatalogOffer> CatalogOffers()
            {
                var offers = new Dictionary<string, ModCatalogOffer>(StringComparer.OrdinalIgnoreCase);
                static ModCatalogOffer Offer(WebInstallModSource item)
                {
                    string[] versions = [.. item.History.Select(r => r.Version.ToString())
                        .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase)];
                    if (versions.Length == 0 && !string.IsNullOrWhiteSpace(item.Listing.Version)) versions = [item.Listing.Version];
                    return new ModCatalogOffer(item.Listing, item.Release.Version.ToString(), CanInstall: true, CanUpdate: true, AvailableVersions: versions);
                }
                foreach (var item in officialSources.Values) offers.TryAdd(item.Listing.Id, Offer(item));
                foreach (var item in communitySources.Values) offers.TryAdd(item.Listing.Id, Offer(item));
                foreach (var item in customSources) offers.TryAdd(item.Listing.Id, Offer(item));
                offers[target.Listing.Id] = Offer(target);
                return offers;
            }
            async Task EnsureAllSourcesAsync()
            {
                if (!officialLoaded) await LoadOfficialAsync().ConfigureAwait(false);
                if (!communityLoaded) await LoadCommunityAsync().ConfigureAwait(false);
                if (!customLoaded) await LoadCustomAsync().ConfigureAwait(false);
            }
            async Task<ModInstallPlan> ResolvePlanAsync(string modId)
            {
                bool targetDisabled = string.Equals(modId, target.Listing.Id, StringComparison.OrdinalIgnoreCase)
                    && targetIsDisabledUpdate;
                var plan = ModCompatibilityResolver.BuildInstallPlan(modId, installed, CatalogOffers(), modules, targetDisabled);
                bool needsSources = plan.Report.Required.Any(r => r.Status is ModRelationStatus.Unavailable
                    or ModRelationStatus.VersionUnavailable or ModRelationStatus.UpdateAvailable);
                if (needsSources && (!officialLoaded || !communityLoaded || !customLoaded))
                {
                    await EnsureAllSourcesAsync().ConfigureAwait(false);
                    plan = ModCompatibilityResolver.BuildInstallPlan(modId, installed, CatalogOffers(), modules, targetDisabled);
                }
                return plan;
            }
            bool ApplyTargetVersion(WebInstallModSource source, string targetVersion, out WebInstallModSource resolved)
            {
                resolved = source;
                if (string.IsNullOrWhiteSpace(targetVersion)) return true;
                string wanted = targetVersion.Trim();
                var matching = source.History.FirstOrDefault(r => r.Version.ToString().Equals(wanted, StringComparison.OrdinalIgnoreCase));
                if (matching is not null) { resolved = source with { Release = matching }; return true; }
                return source.Release.Version.ToString().Equals(wanted, StringComparison.OrdinalIgnoreCase);
            }
            string DescribeDependency(ResolvedModDependency r) =>
                r.RequiredVersion.Length > 0 ? $"{r.Title} ({r.RequiredVersion})" : r.Title;
            static bool SamePublisher(ModPublisher left, ModPublisher right) =>
                left.RepositoryId == right.RepositoryId && left.OwnerId == right.OwnerId
                && left.Source.Channel == right.Source.Channel && left.Source.Branch == right.Source.Branch
                && left.Source.SourceOnly == right.Source.SourceOnly;
            WebInstallModSource? FindSource(string depId, ModEntry? depEntry)
            {
                var official = officialSources.GetValueOrDefault(depId);
                var communitySource = communitySources.GetValueOrDefault(depId);
                var customMatches = customSources.Where(item => item.Listing.Id.Equals(depId, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (depEntry?.Origin?.Publisher is { } origin)
                {
                    if (official is not null && SamePublisher(official.Publisher, origin)) return official;
                    if (communitySource is not null && SamePublisher(communitySource.Publisher, origin)) return communitySource;
                    if (customMatches.FirstOrDefault(item => SamePublisher(item.Publisher, origin)) is { } matchingCustom) return matchingCustom;
                }
                return official ?? communitySource ?? customMatches.FirstOrDefault();
            }
            async Task ChooseUpdateSourceAsync(WebInstallModSource item, ModEntry entry)
            {
                string work = Path.Combine(ModRepository.DownloadsFolder, Guid.NewGuid().ToString("N"));
                string stage = Path.Combine(work, entry.Id);
                Directory.CreateDirectory(stage);
                try
                {
                    var prior = item.History.FirstOrDefault(r => r.Version.ToString().Equals(entry.Version, StringComparison.OrdinalIgnoreCase));
                    var origin = new ModOrigin(1, ModOrigins.ServerKey(RepoPath), entry.Id, entry.Version,
                        ModOrigins.TargetOf(RepoPath, entry), item.Publisher.Official ? "official" : "manual", item.Publisher,
                        prior is null ? null : ReleaseEvidence.From(prior, prior.Sha256), Selected: true);
                    ModOrigins.Stage(SettingsStore.DataDirectory, RepoPath, Snapshot!.ModEnvironment!.Folder, stage, origin, entry, choose: true);
                    SetProgress(L.Text("Recording the update source for {0}…", item.Listing.Name), null, force: true);
                    AppendOutput($"Recording update source for {entry.Id}: {item.Repository}");
                    var result = await _client.RunAsync(Settings, "InstallMod", log: AppendOutput, cancellation: abort.Token,
                        progress: p => { if (!string.IsNullOrWhiteSpace(p.Detail)) AppendOutput($"[{p.Stage}] {p.Detail}"); },
                        mod: new ModRequest(Id: entry.Id, Staged: stage, Target: "Origin")).ConfigureAwait(false);
                    if (result.Snapshot is not null) Snapshot = result.Snapshot;
                    if (!result.Ok) throw new InvalidOperationException(result.Message);
                    Audit.Write(user, null, "mod:choose-source", "ok", $"{entry.Id} ({item.Source}:{item.Repository})");
                }
                finally
                {
                    try { if (Directory.Exists(work)) Directory.Delete(work, true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            async Task<WebOperationResult> InstallOneAsync(WebInstallModSource item, bool isDependency)
            {
                bool incompatible = !ClientCompatibility.Fits(item.Listing.ClientVersions, serverVersion);
                if (incompatible && !allowIncompatible)
                    return new(false, L.Text("Mod {0} ({1}) is not compatible with this server version ({2}).", item.Listing.Name, item.Listing.Version, serverVersion?.ToString() ?? "?"), Snapshot);
                if (incompatible)
                    AppendOutput($"Warning: installing {item.Listing.Id} {item.Listing.Version} despite declared compatibility "
                        + $"{(item.Listing.ClientVersions is { Count: > 0 } declared ? string.Join(", ", declared) : "unknown")} (server {serverVersion?.ToString() ?? "?"}).");
                if (item.Release.Sha256 is null && item.Release.HashAssetId == 0)
                    return new(false, L.Text("The release for {0} has no published SHA-256; it was not installed.", item.Listing.Name), Snapshot);
                SetProgress(L.Text("Downloading mod {0}…", item.Listing.Name), 0, force: true);
                long lastLog = 0;
                int lastPercent = -1;
                StagedMod? staged = null;
                try
                {
                    staged = await ModRepository.DownloadReleaseAsync(http, item.Release, (done, total) =>
                    {
                        double? fraction = total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : null;
                        SetProgress(total > 0
                            ? L.Text("Downloading mod {0}: {1:0.#} of {2:0.#} MB", item.Listing.Name, done / 1e6, total / 1e6)
                            : L.Text("Downloading mod {0}…", item.Listing.Name), fraction);
                        int percent = fraction is { } value ? (int)Math.Round(value * 100) : 0;
                        long now = Environment.TickCount64;
                        if (percent != lastPercent && now - lastLog >= 1500)
                        {
                            lastLog = now;
                            lastPercent = percent;
                            AppendOutput($"Downloading mod {item.Listing.Id}: {done / 1e6:0.#} / {total / 1e6:0.#} MB");
                        }
                    }, abort.Token).ConfigureAwait(false);
                    AppendOutput($"Downloaded mod {staged.Id} {staged.Version}.");
                    if (item.Community && (NativeModsClientStore.HasNativeClientManifest(staged.Folder) != item.Listing.HasNativeClient
                        || ModRepository.HasDisallowedCommunityClientPayload(staged.Folder, item.Listing.NativeClient)))
                        throw new InvalidDataException(item.Source == WebModOffer.CustomSource
                            ? L.Text("The package does not match its catalog entry; nothing was installed.")
                            : L.Text("The community package does not match its catalog entry; nothing was installed."));
                    var installedNow = ModCatalog.Read(Snapshot!);
                    var entry = installedNow.FirstOrDefault(e => e.Id.Equals(staged.Id, StringComparison.OrdinalIgnoreCase));
                    if (entry is not null && entry.Origin?.Publisher is null)
                    {
                        await ChooseUpdateSourceAsync(item, entry).ConfigureAwait(false);
                        installedNow = ModCatalog.Read(Snapshot!);
                        entry = installedNow.FirstOrDefault(e => e.Id.Equals(staged.Id, StringComparison.OrdinalIgnoreCase));
                        if (entry?.Origin?.Publisher is null)
                            throw new InvalidDataException(L.Text("The installed mod changed. Refresh and try again."));
                    }
                    bool isUpdate = entry is not null;
                    var origin = new ModOrigin(1, ModOrigins.ServerKey(RepoPath), staged.Id, staged.Version, staged.Target,
                        item.Publisher.Official ? "official" : "manual", item.Publisher, ReleaseEvidence.From(item.Release, staged.Sha256));
                    ModOrigins.Stage(SettingsStore.DataDirectory, RepoPath, Snapshot!.ModEnvironment!.Folder, staged.Folder, origin, entry);
                    SetProgress(isUpdate ? L.Text("Updating mod {0}…", item.Listing.Name) : L.Text("Installing mod {0}…", item.Listing.Name), null, force: true);
                    var result = await _client.RunAsync(Settings, "InstallMod", log: AppendOutput, cancellation: abort.Token,
                        progress: p => { if (!string.IsNullOrWhiteSpace(p.Detail)) AppendOutput($"[{p.Stage}] {p.Detail}"); },
                        mod: new ModRequest(Id: staged.Id, Staged: staged.Folder, Target: staged.Target)).ConfigureAwait(false);
                    if (result.Snapshot is not null) Snapshot = result.Snapshot;
                    LastFailure = result.Ok ? null : result.Message;
                    string auditSource = $"{item.Source}:{item.Repository}{(incompatible ? ", incompatible override" : "")}";
                    Audit.Write(user, null, isUpdate ? "mod:update" : "mod:install", result.Ok ? "ok" : "failed",
                        $"{staged.Id} {staged.Version} ({auditSource})" + (isDependency ? $" as dependency of {id}" : ""));
                    AppendOutput(result.Ok
                        ? (isUpdate ? L.Text("Mod {0} updated.", item.Listing.Name) : L.Text("Mod {0} installed.", item.Listing.Name))
                        : $"{(isUpdate ? "Update" : "Install")} mod {item.Listing.Id}: {result.Message}");
                    return new(result.Ok, result.Ok
                        ? (isUpdate
                            ? L.Text("Mod {0} updated to {1}. Restart the servers to apply it.", item.Listing.Name, staged.Version)
                            : L.Text("Mod {0} installed. Restart the servers to apply it.", item.Listing.Name))
                        : result.Message, Snapshot);
                }
                finally
                {
                    if (staged is not null) ModRepository.Discard(staged);
                }
            }

            async Task<WebOperationResult?> EnableRequiredDependencyAsync(string depId)
            {
                var enabled = await _client.RunAsync(Settings, "EnableMod", log: AppendOutput, cancellation: abort.Token,
                    mod: new ModRequest(Id: depId)).ConfigureAwait(false);
                if (enabled.Snapshot is not null) Snapshot = enabled.Snapshot;
                if (!enabled.Ok) return new(false, enabled.Message, Snapshot);
                Audit.Write(user, null, "EnableMod", "ok", $"{depId} (required by {id})");
                return null;
            }
            async Task<WebOperationResult?> InstallRequiredDependenciesAsync(ModInstallPlan dependencyPlan)
            {
                if (dependencyPlan.HasBlockingRequired)
                {
                    var blockers = dependencyPlan.Report.Required
                        .Where(r => r.Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable)
                        .Select(DescribeDependency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    return new(false, L.Text("Missing or incompatible dependency: {0}", string.Join(", ", blockers)), Snapshot);
                }
                if (dependencyPlan.HasUnbuiltRequired)
                {
                    var unbuilt = dependencyPlan.UnbuiltRequired.Select(DescribeDependency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    return new(false, L.Text("Missing or incompatible dependency: {0}", string.Join(", ", unbuilt)), Snapshot);
                }
                foreach (var dep in dependencyPlan.Report.Required)
                {
                    if (dep.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable)
                    {
                        bool depUpdate = dep.Status == ModRelationStatus.UpdateAvailable;
                        var depEntry = installed.FirstOrDefault(e => e.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase));
                        var depSource = FindSource(dep.Id, depEntry);
                        if (depSource is null)
                            return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(dep)), Snapshot);
                        if (!ApplyTargetVersion(depSource, dep.TargetVersion, out depSource))
                            return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(dep)), Snapshot);
                        SetProgress(depUpdate ? L.Text("Updating dependency {0}…", dep.Title) : L.Text("Installing dependency {0}…", dep.Title), null, force: true);
                        var installedDep = await InstallOneAsync(depSource, isDependency: true).ConfigureAwait(false);
                        if (!installedDep.Ok) return installedDep;
                        installed = ModCatalog.Read(Snapshot!);
                        var entry = installed.FirstOrDefault(e => e.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase));
                        if (entry is null)
                            return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(dep)), Snapshot);
                        if (!targetIsDisabledUpdate && !entry.Enabled)
                        {
                            if (await EnableRequiredDependencyAsync(dep.Id).ConfigureAwait(false) is { } failure) return failure;
                            installed = ModCatalog.Read(Snapshot!);
                        }
                    }
                    else if (!targetIsDisabledUpdate && dep.Status == ModRelationStatus.Installed && !dep.IsEnabled)
                    {
                        if (await EnableRequiredDependencyAsync(dep.Id).ConfigureAwait(false) is { } failure) return failure;
                        installed = ModCatalog.Read(Snapshot!);
                    }
                }
                var afterPlan = await ResolvePlanAsync(dependencyPlan.ModId).ConfigureAwait(false);
                if (afterPlan.HasMissingRequired || afterPlan.HasBlockingRequired)
                {
                    var blockers = afterPlan.MissingRequired.Select(DescribeDependency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    return new(false, L.Text("Missing or incompatible dependency: {0}", string.Join(", ", blockers)), Snapshot);
                }
                return null;
            }

            var plan = await ResolvePlanAsync(target.Listing.Id).ConfigureAwait(false);
            var conflictsToDisable = disableConflicts ? plan.ActiveConflicts.Select(conflict => conflict.Id).ToArray() : [];
            if (await InstallRequiredDependenciesAsync(plan).ConfigureAwait(false) is { } dependencyFailure)
                return dependencyFailure;
            var targetResult = await InstallOneAsync(target, isDependency: false).ConfigureAwait(false);
            if (!targetResult.Ok) return targetResult;

            var selectedOptional = optionalIds?.Where(ModCatalog.ValidId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            if (selectedOptional.Length > 0)
            {
                await EnsureAllSourcesAsync().ConfigureAwait(false);
                var currentPlan = await ResolvePlanAsync(target.Listing.Id).ConfigureAwait(false);
                foreach (string optId in selectedOptional)
                {
                    var rec = currentPlan.Report.Recommended.FirstOrDefault(r => r.Id.Equals(optId, StringComparison.OrdinalIgnoreCase));
                    if (rec is null) continue;
                    if (rec.Status == ModRelationStatus.Installed && rec.IsBuilt && rec.IsEnabled) continue;
                    if (rec.Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable
                        || (rec.Status == ModRelationStatus.Installed && !rec.IsBuilt))
                        return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(rec)), Snapshot);
                    var optPlan = await ResolvePlanAsync(optId).ConfigureAwait(false);
                    if (await InstallRequiredDependenciesAsync(optPlan).ConfigureAwait(false) is { } optionalDepsFailure)
                        return optionalDepsFailure;
                    installed = ModCatalog.Read(Snapshot!);
                    var optEntry = installed.FirstOrDefault(e => e.Id.Equals(optId, StringComparison.OrdinalIgnoreCase));
                    if (rec.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable)
                    {
                        var optSource = FindSource(optId, optEntry);
                        if (optSource is null)
                            return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(rec)), Snapshot);
                        if (!ApplyTargetVersion(optSource, rec.TargetVersion, out optSource))
                            return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(rec)), Snapshot);
                        SetProgress(L.Text("Installing optional mod {0}…", rec.Title), null, force: true);
                        var optResult = await InstallOneAsync(optSource, isDependency: true).ConfigureAwait(false);
                        if (!optResult.Ok) return optResult;
                        installed = ModCatalog.Read(Snapshot!);
                        optEntry = installed.FirstOrDefault(e => e.Id.Equals(optId, StringComparison.OrdinalIgnoreCase));
                    }
                    if (optEntry is null)
                        return new(false, L.Text("Missing or incompatible dependency: {0}", DescribeDependency(rec)), Snapshot);
                    if (!targetIsDisabledUpdate && !optEntry.Enabled)
                    {
                        if (await EnableRequiredDependencyAsync(optId).ConfigureAwait(false) is { } optEnableFailure)
                            return optEnableFailure;
                        installed = ModCatalog.Read(Snapshot!);
                    }
                }
            }
            if (conflictsToDisable.Length > 0)
            {
                installed = ModCatalog.Read(Snapshot!);
                foreach (string conflictId in conflictsToDisable)
                {
                    var conflict = installed.FirstOrDefault(e => e.Id.Equals(conflictId, StringComparison.OrdinalIgnoreCase));
                    if (conflict is null || !conflict.Enabled) continue;
                    SetProgress(L.Text("Disabling conflicting mod {0}…", conflict.Title), null, force: true);
                    var disabled = await _client.RunAsync(Settings, "DisableMod", log: AppendOutput, cancellation: abort.Token,
                        mod: new ModRequest(Id: conflictId)).ConfigureAwait(false);
                    if (disabled.Snapshot is not null) Snapshot = disabled.Snapshot;
                    Audit.Write(user, null, "DisableMod", disabled.Ok ? "ok" : "failed", $"{conflictId} (conflict with {id})");
                    AppendOutput(disabled.Ok ? $"Mod {conflictId} disabled (conflict with {id})." : $"Disable mod {conflictId}: {disabled.Message}");
                    if (!disabled.Ok) return new(false, disabled.Message, Snapshot);
                    installed = ModCatalog.Read(Snapshot!);
                }
            }
            return targetResult;
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{auditAction} {id}: cancelled");
            Audit.Write(user, null, auditAction, "cancelled", $"{id} ({sourceName})");
            return new(false, L.Text("Operation cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException or TaskCanceledException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"{auditAction} {id}: failed: {e.Message}");
            Audit.Write(user, null, auditAction, "failed", $"{id} ({sourceName}:{repositoryName}): {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    /// <summary>Expands and installs a browser-uploaded mod zip as a fresh folder install. Existing mods are never
    /// overwritten; the staged folder carries a local-folder origin so a later catalog update can record its source.</summary>
    public async Task<WebOperationResult?> InstallUploadedModZipAsync(string zipPath, string? actor = null,
        CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        string temp = Path.Combine(Options.DataDirectory, "uploads", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            if (!OperatingSystem.IsWindows())
                try { File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            string folder = WebModArchive.ExtractToFolder(zipPath, temp);
            return await InstallLocalFolderCoreAsync(folder, actor, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            LastFailure = e.Message;
            Audit.Write(string.IsNullOrWhiteSpace(actor) ? "web" : actor!, null, "mod:local-install", "failed", e.Message);
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Installs a mod folder from a path on the panel's server (an alternative to uploading its zip).</summary>
    public async Task<WebOperationResult?> InstallServerFolderModAsync(string folderPath, string? actor = null,
        CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        if (string.IsNullOrWhiteSpace(folderPath))
            return new(false, L.Text("Enter the server path of the mod folder."), Snapshot);
        string full;
        try { full = Path.GetFullPath(folderPath.Trim()); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, L.Text("Invalid folder path: {0}", e.Message), Snapshot);
        }
        if (!Directory.Exists(full))
            return new(false, L.Text("Folder {0} was not found on this server.", folderPath.Trim()), Snapshot);
        return await InstallLocalFolderCoreAsync(full, actor, cancellation).ConfigureAwait(false);
    }

    async Task<WebOperationResult?> InstallLocalFolderCoreAsync(string sourceFolder, string? actor, CancellationToken cancellation)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(L.Text("Install mod from folder")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (Snapshot is null)
            {
                var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
                if (!inspection.Ok)
                    return new(false, L.Text("Could not read the folder status: {0}", inspection.Error ?? ""), Snapshot);
            }
            if (Snapshot?.ModEnvironment is not { Supported: true } environment)
                return new(false, L.Text("This LocalExile revision does not support mods."), Snapshot);
            StagedMod? staged = null;
            try
            {
                SetProgress(L.Text("Staging the mod folder…"), null, force: true);
                staged = ModRepository.StageFolder(sourceFolder);
                var installed = ModCatalog.Read(Snapshot);
                var existing = installed.FirstOrDefault(entry => entry.Id.Equals(staged.Id, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                    return new(false, L.Text("Uninstall {0} before installing another copy from a folder. Your settings will be kept.", existing.Id), Snapshot);
                var origin = new ModOrigin(1, ModOrigins.ServerKey(RepoPath), staged.Id, staged.Version, staged.Target,
                    "folder", null, null);
                ModOrigins.Stage(SettingsStore.DataDirectory, RepoPath, environment.Folder, staged.Folder, origin, null);
                SetProgress(L.Text("Installing mod {0}…", staged.Id), null, force: true);
                var result = await _client.RunAsync(Settings, "InstallMod", log: AppendOutput, cancellation: abort.Token,
                    progress: p => { if (!string.IsNullOrWhiteSpace(p.Detail)) AppendOutput($"[{p.Stage}] {p.Detail}"); },
                    mod: new ModRequest(Id: staged.Id, Staged: staged.Folder, Target: staged.Target)).ConfigureAwait(false);
                if (result.Snapshot is not null) Snapshot = result.Snapshot;
                LastFailure = result.Ok ? null : result.Message;
                Audit.Write(user, null, "mod:install", result.Ok ? "ok" : "failed", $"{staged.Id} {staged.Version} (folder)");
                AppendOutput(result.Ok ? L.Text("Mod {0} installed.", staged.Id) : $"Install mod {staged.Id}: {result.Message}");
                return new(result.Ok, result.Ok
                    ? L.Text("Mod {0} installed. Restart the servers to apply it.", staged.Id)
                    : result.Message, Snapshot);
            }
            finally
            {
                if (staged is not null) ModRepository.Discard(staged);
            }
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput("Install local mod: cancelled");
            Audit.Write(user, null, "mod:local-install", "cancelled", sourceFolder);
            return new(false, L.Text("Operation cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or TaskCanceledException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"Install local mod: failed: {e.Message}");
            Audit.Write(user, null, "mod:local-install", "failed", $"{sourceFolder}: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    /// <summary>Removes an installed mod through the adapter; the adapter archives replaced files under Mods/.replaced.</summary>
    public Task<WebOperationResult?> UninstallModAsync(string id, CancellationToken cancellation = default, string? actor = null) =>
        ModCatalog.ValidId(id)
            ? OperateAsync("UninstallMod", $"Uninstall mod {id}", new ModRequest(Id: id), cancellation: cancellation, actor: actor, displayTitle: L.Text("Uninstall mod {0}", id))
            : Task.FromResult<WebOperationResult?>(new(false, L.Text("Unsupported mod ID."), Snapshot));

    public Task<WebOperationResult?> BackupAsync(CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("Backup", "Back up now", cancellation: cancellation, actor: actor, displayTitle: L.Text("Back up now"));

    public Task<WebOperationResult?> RestoreBackupAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("RestoreBackup", "Restore saves", backupId: backupId, cancellation: cancellation, actor: actor, displayTitle: L.Text("Restore saves"));

    public Task<WebOperationResult?> DeleteBackupAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("DeleteBackup", "Delete backup", backupId: backupId, cancellation: cancellation, actor: actor, displayTitle: L.Text("Delete backup"));

    public Task<WebOperationResult?> RestoreModChoicesAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("RestoreModChoices", "Restore mod choices", backupId: backupId, cancellation: cancellation, actor: actor, displayTitle: L.Text("Restore mod choices"));

    public async Task<(AccountInventory? Inventory, string? Error)> QueryAccountsAsync(CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return (null, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        if (!PowerShellAvailable) return (null, PowerShellMissingMessage);
        if (!await EnterAsync(L.Text("Read accounts")).ConfigureAwait(false)) return (null, L.Text("Another operation is running."));
        try
        {
            var result = await _client.RunAsync(Settings, "QueryAccounts", cancellation: cancellation).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            RememberPrivateNames(result.AccountData);
            return (result.AccountData, result.Ok ? null : result.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, e.Message);
        }
        finally { Leave(); }
    }

    public Task<WebOperationResult?> ManageAccountAsync(AccountDataRequest request, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("ManageAccount", "Change account", accountData: request, cancellation: cancellation, actor: actor, displayTitle: L.Text("Change account"));

    public async Task<WebOperationResult?> RegisterAccountAsync(AccountRequest request, CancellationToken cancellation = default, string? actor = null)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (LocalExileReleases.IsInstall(RepoPath))
            return await OperateAsync("Register", "Create account", account: request, cancellation: cancellation, actor: actor, displayTitle: L.Text("Create account")).ConfigureAwait(false);
        return await RegisterViaDevHostAsync(request, cancellation, actor).ConfigureAwait(false);
    }

    async Task<WebOperationResult?> RegisterViaDevHostAsync(AccountRequest request, CancellationToken cancellation, string? actor)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(L.Text("Create account")).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        DevHostLease? startedHost = null;
        try
        {
            AppendOutput("> Create account");
            startedHost = await EnsureDevHostAsync(cancellation).ConfigureAwait(false);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, startedHost.Port, cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
            await using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            var payload = new JsonObject { ["op"] = "register", ["name"] = request.Name, ["password"] = request.Password };
            await writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
            string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15), cancellation).ConfigureAwait(false);
            if (line is null) throw new InvalidOperationException(L.Text("The account service closed the connection."));
            var reply = JsonNode.Parse(line) as JsonObject;
            if (reply?["ok"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(reply?["error"]?.ToString() ?? L.Text("The account could not be created."));
            Audit.Write(user, null, "Register", "ok", "Create account");
            AppendOutput("Create account: done");
            return new(true, L.Text("Local account created. Sign in inside the game, then create a character there."), Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException
            or System.ComponentModel.Win32Exception or TimeoutException or SocketException)
        {
            Audit.Write(user, null, "Register", "failed", "Create account");
            AppendOutput($"Create account: failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            if (startedHost is not null)
            {
                var host = startedHost.Host;
                try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
                try { await host.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
                host.Dispose();
            }
            Leave();
        }
    }

    static int FreeLoopbackPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    async Task<DevHostLease> EnsureDevHostAsync(CancellationToken cancellation)
    {
        AppendOutput("Building the account service...");
        var build = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = RepoPath,
        };
        foreach (string argument in new[] { "build", Path.Combine("src", "GameServer.Host"), "-v", "q", "-nologo" }) build.ArgumentList.Add(argument);
        build.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        build.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        build.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        using (var buildProcess = Process.Start(build) ?? throw new InvalidOperationException(L.Text("Could not start dotnet.")))
        {
            using var registration = cancellation.Register(() =>
            {
                try { if (!buildProcess.HasExited) buildProcess.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
            });
            Task<string> stdoutTask = buildProcess.StandardOutput.ReadToEndAsync(cancellation);
            Task<string> stderrTask = buildProcess.StandardError.ReadToEndAsync(cancellation);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await buildProcess.WaitForExitAsync(cancellation).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            if (buildProcess.ExitCode != 0)
                throw new InvalidOperationException(L.Text("Building the account service failed: {0}", (stdout + stderr).Trim()));
        }
        string logs = Path.Combine(RepoPath, "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, "launcher-host.log");
        string err = Path.Combine(logs, "launcher-host.err");
        string hostDll = Path.Combine("src", "GameServer.Host", "bin", "Debug", "net10.0", "GameServer.Host.dll");
        int port = FreeLoopbackPort();
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = RepoPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(hostDll);
        info.Environment["Game_DEV_BIND"] = "127.0.0.1";
        info.Environment["Game_DEV_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        info.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        var logWriter = new StreamWriter(new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, false)) { AutoFlush = true };
        var errWriter = new StreamWriter(new FileStream(err, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, false)) { AutoFlush = true };
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new InvalidOperationException(L.Text("Could not start the account service."));
        }
        catch
        {
            logWriter.Dispose();
            errWriter.Dispose();
            process.Dispose();
            throw;
        }
        try { process.StandardInput.Close(); } catch (IOException) { }
        void WriteLine(StreamWriter writer, string? line)
        {
            if (line is null) return;
            lock (writer)
            {
                try { writer.WriteLine(line); }
                catch (ObjectDisposedException) { }
            }
        }
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string listeningMarker = $"listening on 127.0.0.1:{port}";
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && e.Data.Contains(listeningMarker, StringComparison.Ordinal)) ready.TrySetResult();
            WriteLine(logWriter, e.Data);
        };
        process.ErrorDataReceived += (_, e) => WriteLine(errWriter, e.Data);
        process.Exited += (_, _) => _ = Task.Run(() =>
        {
            try { process.WaitForExit(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
            lock (logWriter) logWriter.Dispose();
            lock (errWriter) errWriter.Dispose();
        });
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (!ready.Task.IsCompleted)
            {
                if (process.HasExited)
                {
                    string detail = TailOfFile(Path.Combine("logs", "launcher-host.err"));
                    if (detail.Length == 0) detail = TailOfFile(Path.Combine("logs", "launcher-host.log"));
                    throw new InvalidOperationException(L.Text("The account service did not start: {0}", detail));
                }
                try { await Task.Delay(100, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (cancellation.IsCancellationRequested) throw;
                    break;
                }
            }
            if (!ready.Task.IsCompleted)
            {
                string detail = TailOfFile(Path.Combine("logs", "launcher-host.err"));
                if (detail.Length == 0) detail = TailOfFile(Path.Combine("logs", "launcher-host.log"));
                throw new InvalidOperationException(L.Text("The account service did not start: {0}", detail));
            }
            AppendOutput($"Account service is listening on 127.0.0.1:{port}");
            return new DevHostLease(process, port);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
            process.Dispose();
            throw;
        }
    }

    public async Task<WebOperationResult?> RefreshAsync(CancellationToken cancellation = default)
    {
        if (!HasLocalExile)
        {
            Snapshot = null;
            InspectError = L.Text("LocalExile is not installed in this folder yet. Open Install & setup to download a release.");
            return new(false, InspectError, null);
        }
        if (!PowerShellAvailable)
        {
            InspectError = PowerShellMissingMessage;
            return new(false, InspectError, Snapshot);
        }
        if (!await EnterAsync(L.Text("Inspect")).ConfigureAwait(false)) return null;
        try
        {
            var result = RefreshInspectOverride is { } inspect
                ? await inspect(cancellation).ConfigureAwait(false)
                : await _client.RunAsync(Settings, "Inspect", cancellation: cancellation).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            InspectError = result.Ok ? null : result.Message;
            return new(result.Ok, result.Message, result.Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            InspectError = e.Message;
            return new(false, e.Message, null);
        }
        finally { Leave(); }
    }

    /// <summary>Test hook replacing the adapter process for operation orchestration tests.</summary>
    internal Func<string, string, CancellationToken, Task<BridgeResult>>? AdapterRunOverride { get; set; }

    /// <summary>Test hook replacing the Inspect adapter call of RefreshAsync.</summary>
    internal Func<CancellationToken, Task<BridgeResult>>? RefreshInspectOverride { get; set; }

    public async Task<WebOperationResult?> OperateAsync(string action, string title, ModRequest? mod = null, string? backupId = null,
        AccountRequest? account = null, AccountDataRequest? accountData = null, CancellationToken cancellation = default, string? actor = null,
        string? displayTitle = null, string? service = null, string? auditAction = null, string? auditDetail = null)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(displayTitle ?? L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            AppendOutput($"> {title}");
            var result = AdapterRunOverride is { } runner
                ? await runner(action, service ?? "All", cancellation).ConfigureAwait(false)
                : await _client.RunAsync(Settings, action, service ?? "All", log: AppendOutput, cancellation: cancellation,
                    progress: p => { if (!string.IsNullOrWhiteSpace(p.Detail)) AppendOutput($"[{p.Stage}] {p.Detail}"); },
                    account: account, backupId: backupId, mod: mod, accountData: accountData).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            LastFailure = result.Ok || result.Cancelled ? null : result.Message;
            Audit.Write(user, null, auditAction ?? action, result.Ok ? "ok" : result.Cancelled ? "cancelled" : "failed", auditDetail ?? title);
            AppendOutput(result.Ok ? $"{title}: done" : result.Cancelled ? $"{title}: cancelled" : $"{title}: {result.Message}");
            return new(result.Ok, result.Message, result.Snapshot, Cancelled: result.Cancelled);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
            or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastFailure = e.Message;
            Audit.Write(user, null, auditAction ?? action, "failed", auditDetail ?? title);
            AppendOutput($"{title}: failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    /// <summary>Checks the folder is a source checkout or release and starts/stops the servers the same way the launcher does.</summary>
    public async Task<WebLiveResult> RunLiveAsync(WebLiveMode mode, bool? noBuild = null, bool? noExtract = null, CancellationToken cancellation = default, string? actor = null)
    {
        if (!HasLocalExile)
        {
            Logs.Write(L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Severity.Warning);
            return new WebLiveResult(-1);
        }
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new WebLiveResult(null);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string action = mode == WebLiveMode.StartServers ? "server:start" : "server:stop";
        string name = mode == WebLiveMode.StartServers ? "Start servers" : "Stop all";
        if (!await EnterAsync(L.Text(name)).ConfigureAwait(false)) return new WebLiveResult(null);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            Logs.Write($"> live.ps1 {(mode == WebLiveMode.StartServers ? "-NoClient" : "-Stop")}");
            int code;
            if (LocalExileReleases.IsInstall(RepoPath))
                code = await RunInstallAsync(mode, abort.Token).ConfigureAwait(false);
            else
                code = await RunSourceLiveAsync(mode, noBuild ?? LaunchSettings.NoBuild, noExtract ?? LaunchSettings.NoExtract, abort.Token).ConfigureAwait(false);
            abort.Token.ThrowIfCancellationRequested();
            Audit.Write(user, null, action, code == 0 ? "ok" : "failed", $"exit {code}");
            Logs.Write($"live.ps1 exited with {code}", code == 0 ? Severity.Info : Severity.Error);
            return new WebLiveResult(code);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, action, "cancelled", "Stop requested");
            Logs.Write($"{name}: cancelled", Severity.Warning);
            return new WebLiveResult(-1, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Audit.Write(user, null, action, "failed", e.Message);
            Logs.Write($"{name} failed: {e.Message}", Severity.Error);
            return new WebLiveResult(-1);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            if (!PowerShellAvailable)
            {
                InspectError = PowerShellMissingMessage;
            }
            else
            {
                try
                {
                    var result = await _client.RunAsync(Settings, "Inspect").ConfigureAwait(false);
                    if (result.Snapshot is not null) Snapshot = result.Snapshot;
                    InspectError = result.Ok ? null : result.Message;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception) { }
            }
            Leave();
        }
    }

    async Task<int> RunSourceLiveAsync(WebLiveMode mode, bool noBuild, bool noExtract, CancellationToken cancellation)
    {
        string relative = File.Exists(Path.Combine(RepoPath, "scripts", "dev", "live.local.ps1")) && Settings.UseLocalProfile
            ? Path.Combine("scripts", "dev", "live.local.ps1") : Path.Combine("scripts", "dev", "live.ps1");
        string script = Path.Combine(RepoPath, relative);
        if (!File.Exists(script)) throw new FileNotFoundException("live.ps1 not found", script);
        string text = File.ReadAllText(script);
        var args = SourceLiveArguments(mode, noBuild, noExtract, Settings.HotReload,
            text.Contains("[switch]$NoHotReload", StringComparison.Ordinal), Settings.CaptureAreaLayouts,
            text.Contains("[switch]$Walkmaps", StringComparison.Ordinal));
        return await RunProcessAsync(Platform.PowerShell, [.. PowerShellScriptArgs(script), .. args], cancellation).ConfigureAwait(false);
    }

    static IEnumerable<string> PowerShellScriptArgs(string script) =>
        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script];

    async Task<int> RunInstallAsync(WebLiveMode mode, CancellationToken cancellation) =>
        mode == WebLiveMode.StartServers
            ? await StartInstallAsync(cancellation).ConfigureAwait(false)
            : await StopInstallAsync(cancellation).ConfigureAwait(false);

    async Task<int> StopInstallAsync(CancellationToken cancellation)
    {
        if (IsServerOnly || _directServers.Count > 0) return await StopServerOnlyAsync(cancellation).ConfigureAwait(false);
        // Ask the release Gateway to save and exit before LocalExile's stop command terminates the server processes,
        // as both server-only mode and desktop Waypoint do.
        await GatewayStopSignal.StopRunningInAsync(RepoPath, TimeSpan.FromSeconds(20), AppendOutput, cancellation).ConfigureAwait(false);
        var result = await LocalExileTool.RunAsync(RepoPath, ["stop"], e =>
        {
            if (!string.IsNullOrWhiteSpace(e.Message)) AppendOutput(e.Message);
        }, output: AppendOutput, stop: cancellation).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Error)) AppendOutput(result.Error);
        if (_installProcess is { } child)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AppendOutput("The release launcher is still stopping; it exits when all servers finish.");
            }
            if (child.HasExited && ReferenceEquals(_installProcess, child)) _installProcess = null;
        }
        return result.Code;
    }

    async Task<int> StartInstallAsync(CancellationToken cancellation)
    {
        if (IsServerOnly) return await StartServerOnlyAsync(cancellation).ConfigureAwait(false);
        if (_directServers.Count > 0) await StopServerOnlyAsync(cancellation).ConfigureAwait(false);
        if (_installProcess is { HasExited: false })
        {
            AppendOutput("Stopping the running release launcher before restarting servers…");
            int stopCode = await StopInstallAsync(cancellation).ConfigureAwait(false);
            if (stopCode != 0 && _installProcess is { HasExited: false }) return stopCode;
        }
        string exe = Path.Combine(RepoPath, LocalExileReleases.Launcher);
        if (!File.Exists(exe)) throw new FileNotFoundException("LocalExile release launcher not found.", exe);
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = RepoPath,
        };
        foreach (string argument in new[] { "run", "--no-client", "--no-update-check", "--json" }) info.ArgumentList.Add(argument);
        info.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("Game_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandleLine(string line)
        {
            if (LocalExileEvent.Parse(line) is { } item)
            {
                if (!string.IsNullOrWhiteSpace(item.Message)) AppendOutput(item.Message);
                else if (item.Name is { Length: > 0 }) AppendOutput(item.Name + (item.Value is { Length: > 0 } value ? $": {value}" : ""));
                if (item.Name == "ready") ready.TrySetResult();
            }
            else if (line.Trim().Length > 0) AppendOutput(line);
        }
        process.OutputDataReceived += (_, e) => { if (e.Data is null) stdoutDone.TrySetResult(); else HandleLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) AppendOutput(e.Data); };
        process.Exited += (_, _) =>
        {
            exited.TrySetResult();
            if (ReferenceEquals(_installProcess, process)) _installProcess = null;
            try { AppendOutput($"Release launcher exited with {process.ExitCode}"); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        };
        _installProcess = process;
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start {exe}");
        }
        catch
        {
            if (ReferenceEquals(_installProcess, process)) _installProcess = null;
            throw;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var registration = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
        });
        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        readyTimeout.CancelAfter(TimeSpan.FromMinutes(5));
        var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, readyTimeout.Token);
        await Task.WhenAny(ready.Task, exited.Task, timeoutTask).ConfigureAwait(false);
        if (!timeoutTask.IsCompleted) readyTimeout.Cancel();
        bool readyNow = ready.Task.IsCompletedSuccessfully;
        if (!readyNow && !process.HasExited)
        {
            AppendOutput(cancellation.IsCancellationRequested
                ? "Starting the servers was cancelled; stopping the release launcher."
                : "The release launcher did not report ready within 5 minutes; stopping it.");
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
            if (ReferenceEquals(_installProcess, process)) _installProcess = null;
            process.Dispose();
            cancellation.ThrowIfCancellationRequested();
            return -1;
        }
        await Task.WhenAny(stdoutDone.Task, Task.Delay(750)).ConfigureAwait(false);
        if (process.HasExited)
        {
            int exitCode;
            try { exitCode = process.ExitCode; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { exitCode = -1; }
            if (ReferenceEquals(_installProcess, process)) _installProcess = null;
            process.Dispose();
            return exitCode;
        }
        return readyNow ? 0 : -1;
    }

    static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { return true; }
    }

    async Task<int> StopServerOnlyAsync(CancellationToken cancellation)
    {
        _stoppingDirectServers = true;
        int stopped = 0, forced = 0, code = 0;
        try
        {
            // 1. Give the Gateway its own graceful stop first (save unsaved progress). LocalExile's `stop` command
            // terminates the servers outright, so it must only run after the Gateway has exited or its grace expired.
            var gatewayPids = new HashSet<int>();
            foreach (var (name, process) in _directServers)
                if (name.Equals("Gateway", StringComparison.OrdinalIgnoreCase) && !SafeHasExited(process)) gatewayPids.Add(process.Id);
            if (gatewayPids.Count == 0 && IsServerOnly && Snapshot?.Services.FirstOrDefault(s => s.Name.Equals("Gateway", StringComparison.OrdinalIgnoreCase)) is { ProcessId: > 0 } service
                && ProcessAlive(service.ProcessId))
                gatewayPids.Add(service.ProcessId);
            if (gatewayPids.Count == 0 && IsServerOnly)
                foreach (int pid in GatewayStopSignal.RunningIn(RepoPath))
                    if (ProcessAlive(pid)) gatewayPids.Add(pid);
            foreach (int pid in gatewayPids)
            {
                var outcome = await GatewayStopSignal.StopAsync(pid, TimeSpan.FromSeconds(20), AppendOutput, cancellation).ConfigureAwait(false);
                if (outcome is GatewayStopOutcome.NotSignaled or GatewayStopOutcome.TimedOut) forced++;
            }
            // 2. Stop Auth, Patch, any Gateway that missed its grace and processes an earlier panel run left behind.
            try
            {
                var result = await LocalExileTool.RunAsync(RepoPath, ["stop"], e =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Message)) AppendOutput(e.Message);
                }, output: AppendOutput, stop: cancellation).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(result.Error)) AppendOutput(result.Error);
                code = result.Code;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                AppendOutput($"LocalExile stop: {e.Message}");
            }
            if (_directServers.Count > 0)
            {
                using (var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    grace.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        await Task.WhenAll(_directServers.Select(s => WaitForExitAsync(s.Process, grace.Token))).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancellation.IsCancellationRequested) throw;
                    }
                }
                foreach (var (name, process) in _directServers.ToArray())
                {
                    try
                    {
                        if (!SafeHasExited(process))
                        {
                            AppendOutput($"{name} server did not stop within 10 s; terminating it now.");
                            process.Kill(entireProcessTree: true);
                            forced++;
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                            timeout.CancelAfter(TimeSpan.FromSeconds(10));
                            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                        }
                        if (SafeHasExited(process)) stopped++;
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
                    {
                        AppendOutput($"{name} server did not stop in time: {e.Message}");
                    }
                    finally { process.Dispose(); }
                }
                _directServers.Clear();
            }
            AppendOutput(stopped > 0 || forced > 0
                ? $"Stopped {stopped} server-only process(es){(forced > 0 ? $", {forced} needed a forced stop" : "")}."
                : "Server-only servers stopped.");
            return code;
        }
        finally { _stoppingDirectServers = false; }
    }

    static async Task WaitForExitAsync(Process process, CancellationToken cancellation)
    {
        try { await process.WaitForExitAsync(cancellation).ConfigureAwait(false); }
        catch (InvalidOperationException) { }
    }

    /// <summary>Starts the release's Patch, Gateway and Auth programs directly from app/ (server-only mode has no
    /// LocalExile.exe run because that launcher insists on a full game client in Client/). Their output goes to the
    /// usual logs/live-*.log and .err files, which the Logs page follows.</summary>
    async Task<int> StartServerOnlyAsync(CancellationToken cancellation)
    {
        var status = GetServerOnlyStatus();
        if (!status.Ready)
            throw new InvalidOperationException(L.Text("Server-only mode is not ready. Missing: {0}", string.Join(", ", status.Missing)));
        AppendOutput("> Start servers (server-only mode, no game client)");
        await StopServerOnlyAsync(cancellation).ConfigureAwait(false);
        EnsureSteamClientConstants();
        Directory.CreateDirectory(Path.Combine(RepoPath, "logs"));
        var config = LocalExileConfig.Read(RepoPath);
        var started = new List<(string Name, Process Process)>();
        static bool PortListening(int port) =>
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
        void EnsurePortFree(int port, string name)
        {
            if (PortListening(port))
                throw new InvalidOperationException(L.Text("Port {0} is already in use; the {1} server was not started.", port, name));
        }
        async Task StopStartedAsync()
        {
            foreach (var (name, process) in started)
                if (name == "Gateway" && !SafeHasExited(process))
                    await GatewayStopSignal.StopAsync(process.Id, TimeSpan.FromSeconds(10), cancellation: CancellationToken.None).ConfigureAwait(false);
            foreach (var (_, process) in started)
            {
                try { if (!SafeHasExited(process)) process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { if (!SafeHasExited(process)) process.WaitForExit(5000); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }
            started.Clear();
        }
        try
        {
            EnsurePortFree(config.PatchPort, "Patch");
            started.Add(("Patch", StartServerOnlyProcess("Patch", [], "patch")));
            await WaitForServerPortAsync("Patch", started[^1].Process, config.PatchPort, 60, "logs/live-patch.log", "logs/live-patch.err", cancellation).ConfigureAwait(false);
            EnsurePortFree(config.GatewayPort, "Gateway");
            started.Add(("Gateway", StartServerOnlyProcess("Gateway", [], "gateway")));
            await WaitForServerPortAsync("Gateway", started[^1].Process, config.GatewayPort, 600, "logs/live-gateway.log", "logs/live-gateway.err", cancellation).ConfigureAwait(false);
            EnsurePortFree(config.LoginPort, "Auth");
            started.Add(("Auth", StartServerOnlyProcess("Auth", ["serve"], "auth")));
            await WaitForServerPortAsync("Auth", started[^1].Process, config.LoginPort, 60, "logs/live-auth.log", "logs/live-auth.err", cancellation).ConfigureAwait(false);
            foreach (var (name, process) in started)
            {
                process.Exited += (_, _) =>
                {
                    if (!_stoppingDirectServers)
                    {
                        try
                        {
                            int code = process.HasExited ? process.ExitCode : -1;
                            AppendOutput($"{name} server exited with {code}.");
                        }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
                    Changed?.Invoke();
                };
                if (process.HasExited) throw new InvalidOperationException($"{name} server stopped right after starting; see logs/live-{name.ToLowerInvariant()}.log.");
            }
            _directServers.AddRange(started);
            AppendOutput("Server-only servers are running directly from app/ (no game client needed).");
            return 0;
        }
        catch
        {
            await StopStartedAsync().ConfigureAwait(false);
            throw;
        }
    }

    Process StartServerOnlyProcess(string name, IReadOnlyList<string> arguments, string logName)
    {
        string exe = ReleaseToolPath("GameServer." + name);
        if (!File.Exists(exe)) throw new FileNotFoundException($"{name} server not found in the release app folder.", exe);
        string logPath = Path.Combine(RepoPath, "logs", $"live-{logName}.log");
        string errPath = Path.Combine(RepoPath, "logs", $"live-{logName}.err");
        // Start the server executable directly as the tracked process, not through cmd.exe or sh: the Gateway's
        // same-user stop pipe is addressed by this process id, and the panel must own the real server process on every
        // platform. Output is streamed into the same live-<name>.log/.err files the Logs page tails.
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = RepoPath,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["PATH"] = Path.Combine(RepoPath, "Tools", "node") + Path.PathSeparator
            + (info.Environment.TryGetValue("PATH", out string? path) ? path : Environment.GetEnvironmentVariable("PATH") ?? "");
        info.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("Game_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["Game_GATEWAY_ENTER"] = "1";
        info.Environment["Game_PACKET_DUMPS"] = Path.Combine("logs", "packets");
        var log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, false)) { AutoFlush = true };
        var err = new StreamWriter(new FileStream(errPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, false)) { AutoFlush = true };
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start the {name} server.");
        }
        catch
        {
            log.Dispose();
            err.Dispose();
            process.Dispose();
            throw;
        }
        try { process.StandardInput.Close(); } catch (IOException) { }
        void Write(StreamWriter writer, string? line)
        {
            if (line is null) return;
            lock (writer)
            {
                try { writer.WriteLine(line); }
                catch (ObjectDisposedException) { }
            }
        }
        process.OutputDataReceived += (_, e) => Write(log, e.Data);
        process.ErrorDataReceived += (_, e) => Write(err, e.Data);
        process.Exited += (_, _) => _ = Task.Run(() =>
        {
            try { process.WaitForExit(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
            lock (log) log.Dispose();
            lock (err) err.Dispose();
        });
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    static string TailOfFile(string relative)
    {
        try
        {
            string path = Path.GetFullPath(relative);
            if (!File.Exists(path)) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new Queue<string>();
            while (reader.ReadLine() is { } line) { lines.Enqueue(line); if (lines.Count > 15) lines.Dequeue(); }
            return string.Join('\n', lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    async Task WaitForServerPortAsync(string name, Process process, int port, int seconds, string log, string err, CancellationToken cancellation)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        SetProgress(L.Text("Starting the {0} server…", name), null, force: true);
        while (!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port))
        {
            cancellation.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                string tail = TailOfFile(log);
                if (tail.Length == 0) tail = TailOfFile(err);
                throw new InvalidOperationException($"The {name} server stopped while starting (exit {process.ExitCode}). {tail}".Trim());
            }
            if (clock.Elapsed.TotalSeconds > seconds)
            {
                string tail = TailOfFile(log);
                throw new InvalidOperationException($"The {name} server did not listen on port {port} in {seconds} s. {tail}".Trim());
            }
            SetProgress(L.Text("Starting the {0} server on port {1}… ({2} s)", name, port, (int)clock.Elapsed.TotalSeconds));
            await Task.Delay(250, cancellation).ConfigureAwait(false);
        }
        // A listener that appeared while the process was starting could belong to another program that grabbed the
        // port first; require our process to stay alive briefly before reporting it up.
        await Task.Delay(500, cancellation).ConfigureAwait(false);
        if (process.HasExited)
            throw new InvalidOperationException($"{name} server stopped right after starting (exit {process.ExitCode}). " + TailOfFile(log).Trim());
        if (!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port))
            throw new InvalidOperationException($"{name} server is not listening on port {port}.");
        AppendOutput($"{name} is up on port {port} after {(int)clock.Elapsed.TotalSeconds} s.");
    }

    async Task<int> RunProcessAsync(string file, IReadOnlyList<string> arguments, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = RepoPath,
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource();
        var outDone = new TaskCompletionSource();
        var errDone = new TaskCompletionSource();
        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, e) => { if (e.Data is null) outDone.TrySetResult(); else AppendOutput(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is null) errDone.TrySetResult(); else AppendOutput(e.Data); };
        if (!process.Start()) throw new InvalidOperationException($"Could not start {file}");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var registration = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
        });
        await exited.Task.ConfigureAwait(false);
        await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(1000)).ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>What the Install &amp; setup page shows; runs off the UI thread and also works before LocalExile exists.</summary>
    public Task<WebInstallStatus> StatusAsync(CancellationToken cancellation = default) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        bool release = IsRelease, checkout = IsCheckout;
        string? version = release ? LocalExileReleases.Installed(RepoPath)?.ToString() : null;
        string? commit = release ? LocalExileReleases.InstalledCommit(RepoPath) : null;
        bool hasSaves = release && LocalExileReleases.HasSaves(RepoPath);
        string clientDir = Path.Combine(RepoPath, "Client");
        bool clientDirExists = Directory.Exists(clientDir);
        bool clientIsLink = clientDirExists && (ClientSettings.IsLink(clientDir)
            || new DirectoryInfo(clientDir).LinkTarget is not null);
        var described = clientDirExists ? ClientLocator.Describe(clientDir) : null;
        bool hasClient = described is { Usable: true };
        string? clientBuild = hasClient ? described!.Build : null;
        string? detected = described is { Kind: ClientKind.Unsupported } ? described.DetectedVersion : null;
        var layout = ClientVersions.Layout(RepoPath);
        var supported = release || checkout
            ? (LocalExileBuilds.Of(RepoPath) ?? []).Select(b => b.Version).Distinct(StringComparer.Ordinal).ToArray()
            : [];
        var keptClients = ClientVersions.Kept(RepoPath);
        var steamBuilds = release ? OfferedSteamBuilds() : [];
        bool steam = release && DepotTool.Supported && steamBuilds.Count > 0;
        return new WebInstallStatus(RepoPath, release, checkout, version, commit,
            release && LocalExileReleases.IsSetUp(RepoPath), hasSaves, hasClient, clientDirExists, clientBuild, detected,
            described?.Bytes ?? 0, clientIsLink, layout.ToString(), supported, ClientCopy.FreeSpace(RepoPath), steam, SteamAccount,
            GetServerOnlyStatus(), keptClients, steamBuilds);
    }, cancellation);

    /// <summary>The newest releases from GitHub, newest version first, compared with the installed release.</summary>
    public async Task<(IReadOnlyList<WebRelease> Releases, string? Error)> ReleasesAsync(CancellationToken cancellation = default)
    {
        try
        {
            using var http = CreateHttpClient();
            var list = (await LocalExileReleases.ListAsync(http, cancellation).ConfigureAwait(false))
                .OrderByDescending(r => r.Version).ToList();
            var installed = IsRelease ? LocalExileReleases.Installed(RepoPath) : null;
            IReadOnlyList<WebRelease> releases = list.Select((release, index) => new WebRelease(release,
                installed is not null && release.Version.CompareTo(installed) == 0,
                installed is null || release.Version.IsNewerThan(installed), index == 0)).ToList();
            return (releases, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidOperationException)
        {
            return ([], e.Message);
        }
    }

    /// <summary>
    /// Downloads and extracts one published release into the managed folder. For an empty folder this is the first
    /// install; over an existing release it is a forward-only update, refused for the same or an older version, with
    /// the saves backed up first. The zip is checked against its published SHA-256 before anything is replaced.
    /// </summary>
    public async Task<WebOperationResult?> InstallReleaseAsync(string tag, CancellationToken cancellation = default, string? actor = null)
    {
        if (ReleaseVersion.Parse(tag) is null) return new(false, L.Text("That is not a LocalExile release tag."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = $"Install LocalExile {tag}";
        string displayTitle = L.Text("Install LocalExile {0}", tag);
        if (!await EnterAsync(displayTitle).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (IsCheckout)
                return new(false, L.Text("This folder is a source checkout. Release installation needs an empty folder or a release install."), Snapshot);
            if (IsRelease)
            {
                SetProgress(L.Text("Checking running services…"));
                var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
                if (!inspection.Ok || inspection.Snapshot is null)
                {
                    AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                    return new(false, InspectFailedMessage, Snapshot);
                }
                var before = inspection.Snapshot;
                if (before is { HasServers: true } or { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                    return new(false, L.Text("Stop the game and all LocalExile servers before updating LocalExile."), before);
            }
            AppendOutput($"> {title}");
            SetProgress(L.Text("Checking the release…"));
            using var http = CreateHttpClient();
            var release = await LocalExileReleases.ByTagAsync(http, tag, abort.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException(L.Text("LocalExile release {0} was not found.", tag));
            var installed = IsRelease ? LocalExileReleases.Installed(RepoPath) : null;
            if (installed is not null && !release.Version.IsNewerThan(installed))
                return new(false, L.Text("LocalExile {0} is already the same or a newer version.", installed), Snapshot);
            if (installed is not null && LocalExileReleases.HasSaves(RepoPath))
            {
                SetProgress(L.Text("Backing up saves before updating…"));
                string? backup = LocalExileReleases.BackUpSaves(RepoPath, installed, DateTime.Now);
                if (backup is not null) AppendOutput($"Saves backed up to {backup}");
            }
            bool extracting = false;
            long lastLogAt = 0;
            int lastPercent = -1;
            // The bar covers the whole install: download is the first half, extraction the second, so it never
            // jumps from 100% back to a new stage's 0%.
            await LocalExileReleases.InstallAsync(http, release, RepoPath,
                (done, total) =>
                {
                    string logLabel = extracting ? "Extracting" : "Downloading";
                    string label = extracting ? L.Text("Extracting") : L.Text("Downloading");
                    string text = total > 0
                        ? L.Text("{0} LocalExile: {1:0.#} of {2:0.#} MB", label, done / 1e6, total / 1e6)
                        : L.Text("{0} LocalExile…", label);
                    double? overall = null;
                    if (total > 0)
                    {
                        double fraction = Math.Clamp((double)done / total, 0d, 1d);
                        overall = extracting ? 0.5 + 0.5 * fraction : 0.5 * fraction;
                    }
                    SetProgress(text, overall);
                    int percent = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                    long now = Environment.TickCount64;
                    if (percent != lastPercent && now - lastLogAt >= 1500)
                    {
                        lastLogAt = now;
                        lastPercent = percent;
                        AppendOutput($"{logLabel}: {done / 1e6:0.#} / {total / 1e6:0.#} MB");
                    }
                }, () =>
                {
                    extracting = true;
                    lastPercent = -1;
                    SetProgress(L.Text("Extracting LocalExile…"), 0.5, force: true);
                    AppendOutput("Extracted; installing files…");
                }, abort.Token).ConfigureAwait(false);
            AppendOutput($"LocalExile {release.Version} installed.");
            Audit.Write(user, null, "release:install", "ok", title);
            var after = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            return new(true, L.Text("LocalExile {0} installed.", release.Version), after.Snapshot ?? Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "release:install", "cancelled", title);
            return new(false, L.Text("Installation cancelled. A running install was not changed."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "release:install", "failed", title);
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    /// <summary>
    /// Runs the release launcher's <c>setup</c> (<c>--json</c>) with a client folder to copy (when there is no client yet)
    /// and an optional first account whose password goes through standard input only. Stopping during a step that writes
    /// the client or keys waits for that step, as the desktop guide does.
    /// </summary>
    public async Task<WebOperationResult?> SetupReleaseAsync(SetupRequest request, CancellationToken cancellation = default, string? actor = null)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Run LocalExile setup";
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (!IsRelease)
                return new(false, L.Text("Setup here is for a LocalExile release install. Install a release first."), Snapshot);
            SetProgress(L.Text("Checking running services…"));
            var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } or { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                return new(false, L.Text("Stop the game and all LocalExile servers before running setup."), before);
            var args = new List<string> { "setup", "--no-update-check" };
            string clientDir = Path.Combine(RepoPath, "Client");
            if (Directory.Exists(clientDir) && !Directory.EnumerateFileSystemEntries(clientDir).Any())
                Directory.Delete(clientDir);
            bool hasClientDir = Directory.Exists(clientDir);
            string? clientSource = string.IsNullOrWhiteSpace(request.ClientFolder) ? null : Path.GetFullPath(request.ClientFolder.Trim());
            if (!hasClientDir)
            {
                if (clientSource is null)
                    return new(false, L.Text("No game client is in this folder yet. Download one from Steam or choose a client folder on this server first."), Snapshot);
                if (!Directory.Exists(clientSource))
                    return new(false, L.Text("The client folder does not exist: {0}", clientSource), Snapshot);
                if (string.Equals(Path.TrimEndingDirectorySeparator(clientSource), Path.TrimEndingDirectorySeparator(RepoPath), StringComparison.OrdinalIgnoreCase))
                    return new(false, L.Text("Choose the Path of Exile client folder, not the LocalExile folder."), Snapshot);
                if (ClientLocator.Describe(clientSource) is not { Usable: true })
                    return new(false, L.Text("That folder is not a Path of Exile {0} client that LocalExile can use. It needs a standalone Content.ggpk or a Steam Bundles2 folder.", string.Join(" / ", ClientLocator.Current)), Snapshot);
                args.AddRange(["--client", clientSource, "--client-mode", "copy"]);
            }
            string? account = string.IsNullOrWhiteSpace(request.AccountName) ? null : request.AccountName.Trim();
            string? password = null;
            if (account is not null)
            {
                if (LocalExileReleases.AccountProblem(account, request.Password ?? "", request.RepeatPassword ?? "") is { } problem)
                    return new(false, problem, Snapshot);
                password = request.Password ?? "";
                args.AddRange(["--account", account, "--password-stdin"]);
            }
            else if (!LocalExileReleases.HasSaves(RepoPath))
            {
                return new(false, L.Text("This install has no account yet. Enter an account name, a password and repeat the password."), Snapshot);
            }
            AppendOutput($"> {title}");
            if (clientSource is not null && !hasClientDir) AppendOutput($"Using client folder: {clientSource}");
            using var end = new CancellationTokenSource();
            string? stage = null;
            bool lateCancel = false;
            using var stopping = abort.Token.Register(() =>
            {
                if (LocalExileReleases.MustFinish(Volatile.Read(ref stage)))
                {
                    Volatile.Write(ref lateCancel, true);
                    return;
                }
                try { end.Cancel(); } catch (ObjectDisposedException) { }
            });
            var result = await LocalExileTool.RunAsync(RepoPath, args, item =>
            {
                if (item.Name is "step" or "progress")
                {
                    if (item.Id is { Length: > 0 } id)
                    {
                        Volatile.Write(ref stage, id);
                        if (Volatile.Read(ref lateCancel) && !LocalExileReleases.MustFinish(id))
                        {
                            try { end.Cancel(); } catch (ObjectDisposedException) { }
                        }
                        string name = LocalExileReleases.Stage(id, item.Message ?? "");
                        if (item.Message is { Length: > 0 } progressText && item.Name == "progress") name += ": " + progressText;
                        SetProgress(name, item.Current is { } current && item.Total is { } total && total > 0 ? (double)current / total : null);
                    }
                    if (item.Message is { Length: > 0 } message) AppendOutput(message);
                }
                else if (item.Message is { Length: > 0 } message)
                {
                    AppendOutput(item.Name switch { "warning" => "warning: ", "error" => "error: ", _ => "" } + message);
                }
            }, line => { if (line.Trim().Length > 0) AppendOutput(line); }, input: password, stop: end.Token).ConfigureAwait(false);
            if (result.NeededOption is { Length: > 0 } option)
            {
                string needed = option switch
                {
                    "--client" => L.Text("LocalExile needs a game client folder before setup can go on."),
                    "--account" or "--password-stdin" => L.Text("LocalExile needs an account name and password before setup can go on."),
                    _ => L.Text("LocalExile needs another option ({0}) that this panel does not provide.", option),
                };
                AppendOutput($"{title}: {needed}");
                Audit.Write(user, null, "release:setup", "failed", title);
                return new(false, needed, Snapshot);
            }
            if (result.Code != 0)
            {
                string error = result.Error ?? L.Text("LocalExile setup exited with code {0}.", result.Code);
                AppendOutput($"{title}: failed: {error}");
                Audit.Write(user, null, "release:setup", "failed", title);
                return new(false, error, Snapshot);
            }
            AppendOutput("LocalExile setup finished.");
            Audit.Write(user, null, "release:setup", "ok", title);
            var after = await InspectWithinGateAsync(CancellationToken.None).ConfigureAwait(false);
            return new(true, L.Text("LocalExile is set up. Start the servers from Overview & control."), after.Snapshot ?? Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "release:setup", "cancelled", title);
            return new(false, L.Text("Setup stopped. Completed steps are kept; run setup again to continue."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "release:setup", "failed", title);
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    /// <summary>Bounded read-only search for Path of Exile clients on the server machine.</summary>
    public Task<ClientSearchResult> FindClientsAsync(CancellationToken cancellation = default) =>
        Task.Run(() => ClientLocator.Find([RepoPath], cancellation, TimeSpan.FromSeconds(8)), cancellation);

    /// <summary>
    /// Removes the install's game client (keeps saves, accounts, keys and the saved game settings) so that another client
    /// can be copied or downloaded. Needs the game and servers stopped; the caller confirms this destructive action first.
    /// </summary>
    public async Task<WebOperationResult?> RemoveClientAsync(CancellationToken cancellation = default, string? actor = null)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Remove game client";
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            if (!IsRelease)
                return new(false, L.Text("Removing the game client here is for a LocalExile release install."), Snapshot);
            SetProgress(L.Text("Checking running services…"));
            var inspection = await InspectWithinGateAsync(cancellation).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } or { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                return new(false, L.Text("Stop the game and all LocalExile servers before removing the game client."), before);
            AppendOutput($"> {title}");
            SetProgress(L.Text("Removing the game client folder…"));
            ClientLocator.RemoveClient(RepoPath);
            AppendOutput("Game client removed; its saved settings are kept for the next client.");
            Audit.Write(user, null, "client:remove", "ok", title);
            var after = await InspectWithinGateAsync(CancellationToken.None).ConfigureAwait(false);
            return new(true, L.Text("Game client removed. Choose a client and run Prepare LocalExile again."), after.Snapshot ?? Snapshot);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Audit.Write(user, null, "client:remove", "cancelled", title);
            return new(false, L.Text("Removing the game client was cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "client:remove", "failed", title);
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    IReadOnlyList<ListedBuild> OfferedSteamBuilds()
    {
        var builds = LocalExileBuilds.Of(RepoPath) ?? [];
        if (builds.Count == 0) return [];
        string client = Path.Combine(RepoPath, "Client");
        var current = ClientVersions.Layout(RepoPath) == ClientLayout.None
            ? null : builds.FirstOrDefault(b => ClientVersions.Holds(client, b));
        var kept = new List<ListedBuild?>();
        foreach (var item in ClientVersions.Kept(RepoPath))
        {
            string? version = item.HalfWayTo ?? item.Version;
            kept.Add(version is null ? null : builds.FirstOrDefault(b =>
                b.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
                && (item.HalfWayToBuild is null || b.ExecutableSha256.Equals(item.HalfWayToBuild, StringComparison.OrdinalIgnoreCase))));
        }
        return ClientVersions.Offered(builds, current, ClientVersions.Unfinished(RepoPath) is null, kept);
    }

    /// <summary>
    /// Downloads a client build this release's LocalExile runs (the newest offered one, or the given version/executable
    /// hash) from Steam, using the embedded (or fetched and SHA-256 checked) official DepotDownloader. The current client
    /// is kept in Clients/ and other kept copies stay. Sign-in is DepotDownloader's own QR code shown on the Install page
    /// (no Steam password reaches Waypoint); only the account name is kept, and DepotDownloader keeps its token itself.
    /// Already downloaded files are resumed; a stop keeps what was fetched.
    /// </summary>
    public async Task<WebOperationResult?> DownloadSteamClientAsync(string? version = null, string? executableSha256 = null,
        CancellationToken cancellation = default, string? actor = null)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Download game client from Steam";
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (!IsRelease)
                return new(false, L.Text("The Steam client download is available for a LocalExile release install."), Snapshot);
            SetProgress(L.Text("Checking running services…"));
            var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } or { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                return new(false, L.Text("Stop the game and all LocalExile servers before downloading a game client."), before);
            var layoutBefore = ClientVersions.Layout(RepoPath);
            if (layoutBefore == ClientLayout.Link)
                return new(false, L.Text("This folder's game client is a link to another folder. Make a copy of it first."), Snapshot);
            if (ClientVersions.Unfinished(RepoPath) is not null)
                return new(false, L.Text("The game client in use is half-way to another version. Finish that switch first."), Snapshot);
            if (!DepotTool.Supported)
                return new(false, L.Text("The Steam download works on 64-bit Windows and Linux only."), Snapshot);
            SetProgress(L.Text("Looking for the client build LocalExile runs…"));
            var offered = await Task.Run(OfferedSteamBuilds, abort.Token).ConfigureAwait(false);
            var build = version is null ? offered.FirstOrDefault()
                : offered.FirstOrDefault(b => b.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
                    && (executableSha256 is null || b.ExecutableSha256.Equals(executableSha256, StringComparison.OrdinalIgnoreCase)));
            if (build is null)
                throw new InvalidOperationException(version is null
                    ? L.Text("LocalExile did not list a Steam client build to download. Update LocalExile or use a client folder on this server.")
                    : L.Text("That client build is not offered by this LocalExile or is already present."));
            AppendOutput($"> {title}");
            long lastToolAt = 0;
            SetProgress(L.Text("Preparing the Steam download tool…"));
            AppendOutput("Preparing DepotDownloader…");
            await DepotTool.InstallAsync(Options.DataDirectory, CreateHttpClient, (done, total) =>
            {
                SetProgress(total > 0 ? L.Text("Preparing DepotDownloader: {0:0.#} of {1:0.#} MB", done / 1e6, total / 1e6) : L.Text("Preparing DepotDownloader…"),
                    total > 0 ? (double)done / total : null);
                long now = Environment.TickCount64;
                if (now - lastToolAt > 1000) { lastToolAt = now; AppendOutput("Preparing DepotDownloader…"); }
            }, abort.Token).ConfigureAwait(false);
            string tool = DepotTool.Executable(Options.DataDirectory);
            string scratch = Path.Combine(DepotTool.Folder(Options.DataDirectory), "signin");
            async Task<string> SignInAsync()
            {
                Volatile.Write(ref _steamQr, null);
                AppendOutput("Waiting for Steam sign-in: scan the QR code with the Steam mobile app.");
                SetProgress(L.Text("Waiting for Steam sign-in — scan the QR code with the Steam mobile app."), null, force: true);
                try
                {
                    string? signed = await SteamDownload.SignInAsync(tool, build, scratch, code =>
                    {
                        Volatile.Write(ref _steamQr, code);
                        Changed?.Invoke();
                    }, AppendOutput, abort.Token).ConfigureAwait(false);
                    if (signed is null || !SteamDownload.IsAccountName(signed))
                        throw new InvalidOperationException(L.Text("Steam sign-in was not completed. Press Download from Steam to try again."));
                    AppendOutput("Signed in to Steam.");
                    return signed;
                }
                finally
                {
                    Volatile.Write(ref _steamQr, null);
                    Changed?.Invoke();
                }
            }
            string? saved = SteamDownload.IsAccountName(SteamAccount) ? SteamAccount : null;
            if (saved is not null) AppendOutput("Using the Steam account DepotDownloader remembered.");
            string? account = saved ?? await SignInAsync().ConfigureAwait(false);
            SetProgress(L.Text("Checking the download size…"));
            var (bytes, sized) = await SteamDownload.SizeAsync(tool, build, account, scratch, AppendOutput, abort.Token).ConfigureAwait(false);
            if (sized.Outcome == SteamOutcome.SignInNeeded)
            {
                _webSettings.SteamAccount = null;
                account = await SignInAsync().ConfigureAwait(false);
                (bytes, sized) = await SteamDownload.SizeAsync(tool, build, account, scratch, AppendOutput, abort.Token).ConfigureAwait(false);
            }
            if (sized.Outcome == SteamOutcome.Stopped) throw new OperationCanceledException(abort.Token);
            if (sized.Outcome == SteamOutcome.NotAvailable) throw new InvalidOperationException(SteamDownload.Explain(sized));
            if (sized.Outcome != SteamOutcome.Done) throw new InvalidOperationException(SteamDownload.Explain(sized));
            if (bytes is not { } size) throw new InvalidOperationException(SteamDownload.Explain(sized));
            _webSettings.SteamAccount = account;
            long needed = ClientVersions.Needed(layoutBefore, SwitchWay.KeepBoth, size, ClientVersions.SizeOf(Path.Combine(RepoPath, "Client")));
            if (ClientCopy.FreeSpace(RepoPath) is { } free && free < needed)
                throw new InvalidOperationException(L.Text("Not enough free space: Path of Exile {0} needs {1:0.#} GB and {2:0.#} GB are free.", build.Version, needed / 1e9, free / 1e9));
            AppendOutput($"Downloading Path of Exile {build.Version} ({build.Name}) from Steam into the folder's Client directory…");
            var result = await ClientVersions.SwitchAsync(RepoPath, build, SwitchWay.KeepBoth, tool, account,
                progress =>
                {
                    double? fraction = progress.Stage == "validate" ? null : progress.Fraction;
                    string detail = progress.Stage == "validate"
                        ? L.Text("Verifying: {0}", progress.Detail)
                        : L.Text("Downloading from Steam: {0}", progress.Detail);
                    SetProgress(detail, fraction);
                }, AppendOutput, abort.Token).ConfigureAwait(false);
            if (result.Outcome == SteamOutcome.Stopped || abort.IsCancellationRequested)
                throw new OperationCanceledException(abort.Token);
            if (result.Outcome == SteamOutcome.SignInNeeded)
            {
                _webSettings.SteamAccount = null;
                throw new InvalidOperationException(L.Text("Steam asks for the sign-in again. Press Download from Steam to sign in."));
            }
            if (result.Outcome != SteamOutcome.Done)
                throw new InvalidOperationException(SteamDownload.Explain(result));
            AppendOutput($"Path of Exile {build.Version} downloaded from Steam.");
            Audit.Write(user, null, "client:steam", "ok", title);
            return new(true, L.Text("Path of Exile {0} downloaded. Run Prepare LocalExile next.", build.Version), Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "client:steam", "cancelled", title);
            return new(false, L.Text("Download stopped. Fetched files are kept and the download continues from them on the next try."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "client:steam", "failed", title);
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _steamQr, null);
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    /// <summary>The local IPv4 addresses a player on the same network could use; empty when none can be found.</summary>
    static string[] LocalIpv4Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    NetworkState BuildNetworkState()
    {
        var config = LocalExileConfig.Read(RepoPath);
        string[] locals = LocalIpv4Addresses();
        string[] allBinds = ["0.0.0.0", "::", "*"];
        bool configRemote = allBinds.Contains(config.LoginBindAddress.Trim()) && allBinds.Contains(config.GatewayBindAddress.Trim());
        bool remote = _webSettings.RemotePlayers ?? configRemote;
        string suggested = locals.FirstOrDefault() ?? "127.0.0.1";
        string gatewayHost = remote
            ? config.GatewayPublicAddress
            : _webSettings.GatewayHost ?? (config.GatewayPublicAddress is "127.0.0.1" or "::1" or "localhost" ? suggested : config.GatewayPublicAddress);
        string playerHost = _webSettings.PlayerHost ?? (remote ? config.GatewayPublicAddress : gatewayHost);
        int relayPort = _webSettings.PatchRelayPort ?? DefaultPatchRelayPort;

        string clientDir = Path.Combine(RepoPath, "Client");
        bool serverOnly = IsServerOnly;
        bool hasPatchedClient = File.Exists(serverOnly ? ServerOnlyPatchedExe : Path.Combine(clientDir, "Game.patched.exe"));
        var layout = ClientVersions.Layout(RepoPath);
        string? layoutText = serverOnly
            ? (File.Exists(ServerOnlyPatchedExe) ? "Steam" : null)
            : layout switch
            {
                ClientLayout.Standalone => "Standalone",
                ClientLayout.Steam => "Steam",
                ClientLayout.Link => "Link",
                _ => null
            };
        string? clientBuild = serverOnly
            ? GetServerOnlyStatus().GameBuild
            : hasPatchedClient && layout is ClientLayout.Standalone or ClientLayout.Steam ? ClientLocator.BuildOf(clientDir) : null;
        string[] supported = HasLocalExile ? (LocalExileBuilds.Of(RepoPath) ?? []).Select(b => b.Version).Distinct(StringComparer.Ordinal).ToArray() : [];
        string? packProblem = !HasLocalExile
            ? L.Text("LocalExile is not installed.")
            : !hasPatchedClient
                ? (serverOnly
                    ? L.Text("Server-only mode needs data/server-only/Game.patched.steam.exe for the player pack.")
                    : L.Text("Prepare LocalExile first: Client/Game.patched.exe is missing."))
                : !serverOnly && layout is not (ClientLayout.Standalone or ClientLayout.Steam)
                    ? L.Text("Client/ prefers a standalone or Steam Path of Exile client to make a player pack.")
                    : null;
        return new(remote, playerHost, gatewayHost, config.LoginPort, config.GatewayPort, config.PatchPort, relayPort,
            config.LoginBindAddress, config.GatewayBindAddress, LocalExileConfig.PathFor(RepoPath), locals,
            _relay.Running, _relay.ListenPort, _relay.TargetPort, _relay.Error, IsRelease, IsCheckout, serverOnly, hasPatchedClient,
            layoutText, clientBuild, supported, packProblem, GetServerOnlyStatus());
    }

    public Task<NetworkState> NetworkStateAsync(CancellationToken cancellation = default) =>
        Task.Run(BuildNetworkState, cancellation);

    /// <summary>
    /// Saves the player address/ports for remote play: writes only the server address keys in Config/localexile.conf,
    /// remembers panel-side choices, and turns the loopback-only Patch forwarding relay on or off. Address and port
    /// changes apply when LocalExile's servers next start.
    /// </summary>
    public async Task<WebOperationResult?> SaveNetworkAsync(NetworkRequest request, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Save network settings";
        string displayTitle = L.Text("Save network settings");
        string playerHost = (request.PlayerHost ?? "").Trim();
        string gatewayHost = (request.GatewayHost ?? "").Trim();
        if (!LocalExileConfig.IsValidHost(playerHost))
            return new(false, L.Text("Player address must be an IPv4 address or a hostname (letters, digits, dots and hyphens, no port)."), Snapshot);
        if (!LocalExileConfig.IsValidGatewayAddress(gatewayHost))
            return new(false, L.Text("Gateway public address must be an IPv4 address (no hostname or port): LocalExile parses it as an IP when sending players into the game."), Snapshot);
        if (!LocalExileConfig.IsValidPort(request.LoginPort) || !LocalExileConfig.IsValidPort(request.GatewayPort)
            || !LocalExileConfig.IsValidPort(request.PatchPort) || !LocalExileConfig.IsValidPort(request.PatchRelayPort))
            return new(false, L.Text("All ports must be between 1 and 65535."), Snapshot);
        int[] ports = [request.LoginPort, request.GatewayPort, request.PatchPort, request.PatchRelayPort];
        if (ports.Distinct().Count() != ports.Length)
            return new(false, L.Text("Login, Gateway, Patch and Patch relay ports must all be different."), Snapshot);
        if (request.RemotePlayers && request.PatchPort == request.PatchRelayPort)
            return new(false, L.Text("The Patch relay port must differ from the Patch port."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        if (!await EnterAsync(displayTitle).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            LocalExileConfig.Update(RepoPath, new Dictionary<string, string>
            {
                [LocalExileConfig.LoginBindKey] = request.RemotePlayers ? "0.0.0.0" : "127.0.0.1",
                [LocalExileConfig.GatewayBindKey] = request.RemotePlayers ? "0.0.0.0" : "127.0.0.1",
                [LocalExileConfig.LoginPortKey] = request.LoginPort.ToString(),
                [LocalExileConfig.GatewayPortKey] = request.GatewayPort.ToString(),
                [LocalExileConfig.PatchPortKey] = request.PatchPort.ToString(),
                [LocalExileConfig.GatewayPublicKey] = request.RemotePlayers ? gatewayHost : "127.0.0.1",
            });
            _webSettings.SaveNetwork(playerHost, gatewayHost, request.RemotePlayers, request.PatchRelayPort);
            _relay.Apply(request.RemotePlayers, request.PatchRelayPort, request.PatchPort);
            AppendOutput($"> Network settings saved: remote {(request.RemotePlayers ? "on" : "off")}, player address {playerHost}, "
                + $"login {request.LoginPort}, gateway {gatewayHost}:{request.GatewayPort}, patch {request.PatchPort}, relay {request.PatchRelayPort} ({( _relay.Running ? "running" : "stopped")})");
            string detail = $"remote={(request.RemotePlayers ? "on" : "off")} player={playerHost} login={request.LoginPort} gateway={gatewayHost}:{request.GatewayPort} patch={request.PatchPort} relay={request.PatchRelayPort}";
            if (_relay.Error is { Length: > 0 } relayError)
            {
                Audit.Write(user, null, "network:save", "failed", $"{detail}; relay: {relayError}");
                return new(false, L.Text("Settings were saved, but the Patch relay is not running: {0}", relayError), Snapshot);
            }
            Audit.Write(user, null, "network:save", "ok", detail);
            return new(true, L.Text("Network settings saved. Restart LocalExile servers to apply address or port changes."), Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Audit.Write(user, null, "network:save", "failed", title);
            AppendOutput($"{title}: failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    /// <summary>
    /// Builds a temporary zip with the patched executable, the gateway list pointing at the player address and a README
    /// with connection steps. Needs remote players saved and the Patch relay running, and a prepared client with the same
    /// layout as the server's Client folder. The caller serves the file and deletes it after the response.
    /// </summary>
    public async Task<PlayerPackResult> BuildPlayerPackAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Build player pack";
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."));
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        string? temporary = null;
        bool completed = false;
        try
        {
            var state = BuildNetworkState();
            if (state.PackProblem is { Length: > 0 } problem) return new(false, problem);
            if (!state.RemotePlayers) return new(false, L.Text("Enable remote players and save the network settings first."));
            if (!state.RelayRunning) return new(false, state.RelayError is { Length: > 0 } error
                ? L.Text("The Patch relay is not running: {0}", error)
                : L.Text("The Patch relay is not running. Save the network settings with a free Patch relay port first."));
            if (state.ClientLayout is not ("Standalone" or "Steam")) return new(false, L.Text("The client layout must be standalone or Steam."));
            string folder = Path.Combine(Options.DataDirectory, "packs");
            Directory.CreateDirectory(folder);
            foreach (string stale in Directory.EnumerateFiles(folder, "tmp-*.zip"))
            {
                try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(stale) > TimeSpan.FromHours(1)) File.Delete(stale); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            temporary = Path.Combine(folder, $"tmp-{Guid.NewGuid():N}.zip");
            AppendOutput($"> {title}: {state.ClientLayout} client for {state.PlayerHost}:{state.LoginPort} (patch relay port {state.RelayListenPort})");
            byte[] gateway = LocalExileConfig.GatewayListBytes(state.PlayerHost, state.LoginPort);
            string patchedSource = state.ServerOnly ? ServerOnlyPatchedExe : Path.Combine(RepoPath, "Client", "Game.patched.exe");
            string readme = BuildPlayerPackReadme(state);
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                await AddFileAsync(archive, "Game.patched.exe", patchedSource, abort.Token).ConfigureAwait(false);
                AddBytes(archive, "gateway_list.txt", gateway);
                if (state.ClientLayout == "Steam") AddBytes(archive, "Bundles2/gateway_list.txt", gateway);
                AddBytes(archive, "README.txt", Encoding.UTF8.GetBytes(readme));
            }
            string fileName = $"localexile-player-pack-{SanitizeFileName(state.ClientLayout)}.zip";
            AppendOutput($"Player pack built ({new FileInfo(temporary).Length / 1e6:0.#} MB).");
            Audit.Write(user, null, "players:pack", "ok", $"Player pack for {state.PlayerHost}:{state.LoginPort}, {state.ClientLayout}");
            completed = true;
            return new(true, L.Text("Player pack ready."), temporary, fileName);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "players:pack", "cancelled", title);
            return new(false, L.Text("Building the player pack was cancelled."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "players:pack", "failed", title);
            return new(false, e.Message);
        }
        finally
        {
            // Keep an unfinished/failed temp file out of the packs folder; the successful one is returned to the caller.
            if (!completed && temporary is not null)
            {
                try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    static async Task AddFileAsync(ZipArchive archive, string name, string source, CancellationToken stop)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        await using var output = entry.Open();
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await input.CopyToAsync(output, stop).ConfigureAwait(false);
    }

    static void AddBytes(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var output = entry.Open();
        output.Write(bytes);
    }

    static string SanitizeFileName(string value) =>
        new(value.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());

    string LeceCacheDirectory => Path.Combine(Options.DataDirectory, "data", "lece-cache");

    static bool HasLeceBundle(string folder) =>
        File.Exists(Path.Combine(folder, "LocalExile.ClientHost.dll"))
        && File.Exists(Path.Combine(folder, "version.dll"))
        && File.Exists(Path.Combine(folder, "nativemods-host", "LocalExile.Client.Host.dll"))
        && File.Exists(Path.Combine(folder, "nativemods-host", "addresses", "3.29.3d.json"));

    static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    const string LeceVersionSuffix = ".version", LeceCheckedSuffix = ".checked";
    static readonly TimeSpan LeceCheckInterval = TimeSpan.FromHours(24);
    string LeceVersionFile => LeceCacheDirectory + LeceVersionSuffix;
    string LeceCheckedFile => LeceCacheDirectory + LeceCheckedSuffix;

    void TouchLeceChecked()
    {
        try { File.WriteAllText(LeceCheckedFile, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    async Task<string> EnsureLeceBundleAsync(HttpClient http, Action<string, double?> progress, CancellationToken stop)
    {
        string cache = LeceCacheDirectory;
        bool cached = HasLeceBundle(cache);
        if (cached)
        {
            try
            {
                string checkedFile = LeceCheckedFile;
                if (File.Exists(checkedFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(checkedFile) < LeceCheckInterval) return cache;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        NativeModsReleaseInfo? release;
        try
        {
            release = await NativeModsReleases.LatestAsync(http, stop).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (cached && !stop.IsCancellationRequested) return cache;
            throw;
        }
        if (release is null)
        {
            if (cached) return cache;
            throw new InvalidOperationException(L.Text("No LECE release was found on GitHub."));
        }
        string cachedVersion = "";
        if (cached)
        {
            try { cachedVersion = (await File.ReadAllTextAsync(LeceVersionFile, stop).ConfigureAwait(false)).Trim(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (cached && cachedVersion == release.Version)
        {
            TouchLeceChecked();
            return cache;
        }
        progress(L.Text("Downloading LECE (LocalExile Client Extender)…"), null);
        var staged = await NativeModsReleases.DownloadAndStageAsync(http, release, (done, total) =>
        {
            progress(total > 0
                ? L.Text("Downloading LECE {0}: {1:0.#} of {2:0.#} MB", release.Version, done / 1e6, total / 1e6)
                : L.Text("Downloading LECE {0}…", release.Version), total > 0 ? Math.Clamp((double)done / total, 0d, 1d) : null);
        }, stop).ConfigureAwait(false);
        string temp = cache + ".tmp-" + Guid.NewGuid().ToString("N");
        string old = cache + ".old-" + Guid.NewGuid().ToString("N");
        try
        {
            string root = Path.GetDirectoryName(staged.NativeShimPath)
                ?? throw new InvalidDataException(L.Text("The LECE bundle has no host directory."));
            CopyDirectory(root, temp);
            if (!HasLeceBundle(temp))
                throw new InvalidDataException(L.Text("The LECE bundle does not contain the expected client files."));
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            bool movedOld = false;
            if (Directory.Exists(cache))
            {
                Directory.Move(cache, old);
                movedOld = true;
            }
            try { Directory.Move(temp, cache); }
            catch
            {
                if (movedOld && Directory.Exists(old) && !Directory.Exists(cache)) Directory.Move(old, cache);
                throw;
            }
            TryDeleteDirectory(old);
            File.WriteAllText(LeceVersionFile, release.Version);
            TouchLeceChecked();
            return cache;
        }
        finally
        {
            TryDeleteDirectory(temp);
            NativeModsReleases.Discard(staged);
        }
    }

    static string BuildClientInstallScript(string layout)
    {
        string layoutName = layout == "Standalone" ? "Standalone (Content.ggpk)" : "Steam (Bundles2)";
        string marker = layout == "Standalone" ? "Content.ggpk" : @"Bundles2\_.index.bin";
        return $$"""
            param([string]$ClientDir = "")
            $ErrorActionPreference = "Stop"
            $packRoot = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
            $markerName = '{{marker}}'
            if (-not $ClientDir) {
                if (Test-Path -LiteralPath (Join-Path $packRoot $markerName)) {
                    $ClientDir = $packRoot
                    Write-Host "Using this client folder: $ClientDir"
                } else {
                    $ClientDir = Read-Host "Path to your Path of Exile client folder (a copy you keep for LocalExile)"
                }
            }
            $ClientDir = $ClientDir.Trim().Trim('"')
            if (-not (Test-Path -LiteralPath $ClientDir -PathType Container)) {
                throw "Client folder '$ClientDir' was not found."
            }
            $targetRoot = [IO.Path]::GetFullPath($ClientDir).TrimEnd('\')
            $inPlace = $targetRoot -ieq $packRoot
            if (-not (Test-Path -LiteralPath (Join-Path $targetRoot $markerName))) {
                if ($inPlace) {
                    throw "This folder is the extracted pack, not a Path of Exile client ('$markerName' is missing). Extract the zip into a new folder and run the installer again, or extract it directly into your compatible {{layoutName}} client copy."
                }
                throw "This pack is for a {{layoutName}} client, but '$markerName' was not found in '$targetRoot'. Point to your matching Path of Exile client copy."
            }
            if ($inPlace) {
                Write-Host "Finishing the in-place installation in $targetRoot ..."
            } else {
                Write-Host "Installing LocalExile client files into $targetRoot ..."
            }
            $leceFolder = Join-Path $packRoot "lece"
            if (Test-Path -LiteralPath $leceFolder -PathType Container) {
                Copy-Item -Path (Join-Path $leceFolder "*") -Destination $targetRoot -Recurse -Force
                if ($inPlace) {
                    Remove-Item -LiteralPath $leceFolder -Recurse -Force
                }
            } elseif (-not $inPlace -or -not (Test-Path -LiteralPath (Join-Path $targetRoot "LocalExile.ClientHost.dll"))) {
                throw "The pack is incomplete: the 'lece' folder is missing. Extract the whole zip first."
            }
            $packMods = Join-Path $packRoot "client-mods"
            if (Test-Path -LiteralPath $packMods) {
                $targetMods = Join-Path $targetRoot "Mods"
                New-Item -ItemType Directory -Force -Path $targetMods | Out-Null
                Get-ChildItem -LiteralPath $packMods -Directory | ForEach-Object {
                    $existing = Join-Path $targetMods $_.Name
                    if (Test-Path -LiteralPath $existing) {
                        Remove-Item -LiteralPath $existing -Recurse -Force
                    }
                    Copy-Item -LiteralPath $_.FullName -Destination $existing -Recurse -Force
                }
                if ($inPlace) {
                    Remove-Item -LiteralPath $packMods -Recurse -Force
                }
            }
            $mergedCache = Join-Path $targetRoot "Mods\.merged-cache"
            if (Test-Path -LiteralPath $mergedCache) {
                Remove-Item -LiteralPath $mergedCache -Recurse -Force
            }
            if (-not $inPlace) {
                Copy-Item -LiteralPath (Join-Path $packRoot "Game.patched.exe") -Destination (Join-Path $targetRoot "Game.patched.exe") -Force
                Copy-Item -LiteralPath (Join-Path $packRoot "gateway_list.txt") -Destination (Join-Path $targetRoot "gateway_list.txt") -Force
                $bundleGateway = Join-Path $packRoot "Bundles2\gateway_list.txt"
                if (Test-Path -LiteralPath $bundleGateway) {
                    New-Item -ItemType Directory -Force -Path (Join-Path $targetRoot "Bundles2") | Out-Null
                    Copy-Item -LiteralPath $bundleGateway -Destination (Join-Path $targetRoot "Bundles2\gateway_list.txt") -Force
                }
                Copy-Item -LiteralPath (Join-Path $packRoot "Play-LocalExile.cmd") -Destination (Join-Path $targetRoot "Play-LocalExile.cmd") -Force
            }
            Write-Host ""
            Write-Host "Done. Start the game with Play-LocalExile.cmd in $targetRoot"
            """;
    }

    static string BuildClientInstallCmd() =>
        "@echo off\r\npowershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0Install-ClientAddons.ps1\" %*\r\nif errorlevel 1 pause\r\n";

    static string BuildPlayCmd(NetworkState state) => string.Join("\r\n",
        "@echo off",
        "setlocal",
        "cd /d \"%~dp0\"",
        "set \"LECE_HOST_DIR=%~dp0nativemods-host\"",
        "set \"LECE_ADDRESSES_DIR=%~dp0nativemods-host\\addresses\"",
        "set \"LECE_MODS_DIR=%~dp0Mods\"",
        "set \"LECE_LOG_PATH=%~dp0logs\\lece.log\"",
        "set \"NATIVEMODS_HOST_DIR=%~dp0nativemods-host\"",
        "set \"NATIVEMODS_ADDRESSES_DIR=%~dp0nativemods-host\\addresses\"",
        "set \"NATIVEMODS_MODS_DIR=%~dp0Mods\"",
        "set \"NATIVEMODS_LOG_PATH=%~dp0logs\\lece.log\"",
        "if not exist \"%~dp0logs\" mkdir \"%~dp0logs\"",
        $"start \"\" \"%~dp0Game.patched.exe\" --patching-server {state.PlayerHost}:{state.RelayListenPort}",
        "") + "\r\n";

    static void EnableClientManifest(string path)
    {
        var json = JsonNode.Parse(File.ReadAllText(path),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            ?? throw new InvalidDataException("Client mod.json must contain an object.");
        string key = json.Select(pair => pair.Key).FirstOrDefault(k => k.Equals("enabled", StringComparison.OrdinalIgnoreCase)) ?? "enabled";
        bool now = json[key] is JsonValue value && value.TryGetValue(out bool enabled) ? enabled : true;
        if (now) return;
        json[key] = true;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Builds one download for a Windows player: the patched client files and gateway lists, LECE
    /// (LocalExile Client Extender), client parts of the installed enabled mods and an installer script. Client mods
    /// go through the same <see cref="WaypointModInstaller"/> deployment as desktop Waypoint (text overlays encoded
    /// for the game, client assemblies beside their manifest, no server files). The player still needs their own
    /// compatible Path of Exile client copy; the script merges these files into it.</summary>
    public async Task<PlayerPackResult> BuildFullClientPackAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Build full client pack";
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."));
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        string id = Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Options.DataDirectory, "packs");
        string? temporary = null;
        string? workDir = null;
        bool completed = false;
        try
        {
            var state = BuildNetworkState();
            if (state.PackProblem is { Length: > 0 } problem) return new(false, problem);
            if (!state.RemotePlayers) return new(false, L.Text("Enable remote players and save the network settings first."));
            if (!state.RelayRunning) return new(false, state.RelayError is { Length: > 0 } error
                ? L.Text("The Patch relay is not running: {0}", error)
                : L.Text("The Patch relay is not running. Save the network settings with a free Patch relay port first."));
            if (state.ClientLayout is not ("Standalone" or "Steam")) return new(false, L.Text("The client layout must be standalone or Steam."));
            Directory.CreateDirectory(folder);
            foreach (string stale in Directory.EnumerateFileSystemEntries(folder, "tmp-*"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(stale) <= TimeSpan.FromHours(1)) continue;
                    if (Directory.Exists(stale)) Directory.Delete(stale, recursive: true);
                    else File.Delete(stale);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            temporary = Path.Combine(folder, $"tmp-{id}.zip");
            workDir = Path.Combine(folder, $"tmp-{id}");
            string syntheticRoot = Path.Combine(workDir, "client");
            Directory.CreateDirectory(syntheticRoot);
            AppendOutput($"> {title}: {state.ClientLayout} client for {state.PlayerHost}:{state.LoginPort} (patch relay port {state.RelayListenPort})");
            byte[] gateway = LocalExileConfig.GatewayListBytes(state.PlayerHost, state.LoginPort);
            string patchedSource = state.ServerOnly ? ServerOnlyPatchedExe : Path.Combine(RepoPath, "Client", "Game.patched.exe");
            using var http = CreateToolHttpClient();
            string leceDir = await EnsureLeceBundleAsync(http, (text, fraction) => SetProgress(text, fraction, force: true), abort.Token).ConfigureAwait(false);
            string modsRoot = Snapshot?.ModEnvironment is { Supported: true } modEnvironment && !string.IsNullOrWhiteSpace(modEnvironment.Folder)
                ? modEnvironment.Folder
                : Path.Combine(RepoPath, "Mods", "Binaries");
            var modSnapshot = new RuntimeSnapshot(RepoPath, "", "", "", "", "", [], [], [],
                ModEnvironment: new ModEnvironment(true, modsRoot, true));
            ModEntry[] installed = ModCatalog.Read(modSnapshot);
            int addonMods = 0;
            var clientModLines = new List<string>();
            var skipped = new List<string>();
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                await AddFileAsync(archive, "Game.patched.exe", patchedSource, abort.Token).ConfigureAwait(false);
                AddBytes(archive, "gateway_list.txt", gateway);
                if (state.ClientLayout == "Steam") AddBytes(archive, "Bundles2/gateway_list.txt", gateway);
                foreach (string path in Directory.EnumerateFiles(leceDir, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(leceDir, path).Replace('\\', '/');
                    await AddFileAsync(archive, "lece/" + relative, path, abort.Token).ConfigureAwait(false);
                }
                foreach (var mod in installed.Where(m => m.Enabled && m.NativeClient is not null).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
                {
                    if (!ModCatalog.ValidId(mod.Id))
                    {
                        skipped.Add($"{(mod.Title.Length > 0 ? mod.Title : mod.Id)} ({mod.Id}): unsupported mod ID");
                        continue;
                    }
                    string modDir = mod.Folder;
                    if (string.IsNullOrEmpty(modDir) || !Directory.Exists(modDir))
                        modDir = Path.Combine(RepoPath, "Mods", "Binaries", mod.Id);
                    if (!Directory.Exists(modDir) || !ModCatalog.Physical(modDir))
                    {
                        skipped.Add($"{mod.Title} ({mod.Id}): mod folder not found");
                        continue;
                    }
                    InstallAuditReport audit;
                    try
                    {
                        // Deploy only the client half through Waypoint's own installer so loose text overlays are
                        // encoded for the game and the client assembly/manifest match desktop Waypoint exactly.
                        audit = new WaypointModInstaller().Install(modDir, syntheticRoot, new InstallOptions
                        {
                            DeployServerFiles = false,
                            UpdateModState = false,
                            DeployLooseOverlays = true,
                            PackClientBundle = false,
                            RebuildMergedCache = false,
                            IncludeLeceBridge = false,
                            AllowRawAccess = true,
                            AllowConflicts = true,
                        });
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or JsonException or InvalidOperationException or ArgumentException)
                    {
                        skipped.Add($"{mod.Title} ({mod.Id}): {e.Message}");
                        AppendOutput($"Client addon skipped: {mod.Id}: {e.Message}");
                        continue;
                    }
                    string deployed = Path.Combine(syntheticRoot, "Client", "Mods", mod.Id);
                    if (!audit.Succeeded || !Directory.Exists(deployed))
                    {
                        string reason = audit.FailureReason ?? L.Text("client files were not deployed");
                        skipped.Add($"{mod.Title} ({mod.Id}): {reason}");
                        AppendOutput($"Client addon skipped: {mod.Id}: {reason}");
                        continue;
                    }
                    string clientManifest = Path.Combine(deployed, "mod.json");
                    if (!File.Exists(clientManifest) || !ModCatalog.Physical(clientManifest))
                    {
                        skipped.Add($"{mod.Title} ({mod.Id}): client mod.json is missing");
                        continue;
                    }
                    EnableClientManifest(clientManifest);
                    foreach (string source in Directory.EnumerateFiles(deployed, "*", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        string relative = Path.GetRelativePath(deployed, source).Replace('\\', '/');
                        if (!ModCatalog.Physical(source)
                            || relative.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Contains(':')))
                            throw new InvalidDataException($"Unsafe client file path for mod {mod.Id}.");
                        await AddFileAsync(archive, $"client-mods/{mod.Id}/{relative}", source, abort.Token).ConfigureAwait(false);
                    }
                    addonMods++;
                    clientModLines.Add($"- {mod.Title} ({mod.Id} {mod.Version})" + (mod.NativeClient?.RawAccess == true ? " [raw memory access]" : ""));
                    AppendOutput($"Client addon: {mod.Id} {mod.Version}; {clientModLines[^1]}");
                }
                AddBytes(archive, "Install-ClientAddons.ps1", Encoding.UTF8.GetBytes(BuildClientInstallScript(state.ClientLayout)));
                AddBytes(archive, "Install-ClientAddons.cmd", Encoding.ASCII.GetBytes(BuildClientInstallCmd()));
                AddBytes(archive, "Play-LocalExile.cmd", Encoding.ASCII.GetBytes(BuildPlayCmd(state)));
                AddBytes(archive, "README.txt", Encoding.UTF8.GetBytes(BuildFullClientPackReadme(state, addonMods, clientModLines, skipped)));
            }
            string fileName = $"localexile-client-pack-{SanitizeFileName(state.ClientLayout)}.zip";
            AppendOutput($"Full client pack built ({new FileInfo(temporary).Length / 1e6:0.#} MB, {addonMods} client mod(s), {skipped.Count} skipped).");
            Audit.Write(user, null, "players:client-pack", "ok", $"Client pack for {state.PlayerHost}:{state.LoginPort}, {state.ClientLayout}, {addonMods} client mod(s), {skipped.Count} skipped");
            completed = true;
            return new(true, L.Text("Full client pack ready."), temporary, fileName);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "players:client-pack", "cancelled", title);
            return new(false, L.Text("Building the client pack was cancelled."));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException or TaskCanceledException or ArgumentException)
        {
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "players:client-pack", "failed", title);
            return new(false, e.Message);
        }
        finally
        {
            if (!completed && temporary is not null)
            {
                try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (workDir is not null) TryDeleteDirectory(workDir);
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    static string BuildFullClientPackReadme(NetworkState state, int clientMods, IReadOnlyList<string> clientModLines, IReadOnlyList<string> skipped)
    {
        string layout = state.ClientLayout ?? "Steam";
        string modList = clientModLines.Count == 0
            ? "  (none: only the base game and LECE are included)"
            : string.Join("\n", clientModLines.Select(line => "  " + line));
        string skippedBlock = skipped.Count == 0
            ? ""
            : "\nPACK WARNINGS\n" + string.Join("\n", skipped.Select(w => "- " + w + " (its client part is missing from this pack)")) + "\n";
        string layoutNote = layout == "Standalone"
            ? $"""
              Standalone layout extra step (Content.ggpk):
              This installer does not change Content.ggpk. Apply this server's login list with LocalExile's
              Patch tool (in the release app folder):
                  GameServer.Patch gateway "<client folder>" --login {state.PlayerHost}:{state.LoginPort}
              A loose gateway_list.txt is not read by a standalone client.
              """
            : "";
        var hosts = new[] { state.PlayerHost, state.GatewayHost }
            .Where(host => host.Length > 0 && !LocalExileConfig.IsIp(host))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string hostsSection = hosts.Length == 0
            ? "Player address is an IP address: no hosts file entry is needed."
            : "Add these lines to the player's hosts file (C:\\Windows\\System32\\drivers\\etc\\hosts, as administrator):\n"
              + string.Join("\n", hosts.Select(host => $"    <server-ip>    {host}"));
        return $"""
            LocalExile full client pack ({layout})
            =====================================
            Server player address : {state.PlayerHost}
            Login (gateway list)  : {state.PlayerHost}:{state.LoginPort}
            Gateway (instances)   : {state.GatewayHost}:{state.GatewayPort}
            Patching server       : {state.PlayerHost}:{state.RelayListenPort}
            Client mods included  : {clientMods} (+ LECE client extender)
            {modList}

            WHAT IS IN THIS ZIP
            - Game.patched.exe, gateway_list.txt (plus Bundles2\gateway_list.txt for Steam layout)
            - lece\ : LECE (LocalExile Client Extender), the optional client mod loader
            - client-mods\ : client parts of the enabled server mods that have a LECE client part; the installer copies them into Mods\ in your client copy
            - Install-ClientAddons.cmd / .ps1 : one-step installer
            - Play-LocalExile.cmd : launcher with LECE enabled and the patch relay address already set

            REQUIREMENTS
            - Windows 10/11 x64 and your own compatible Path of Exile 3.29.3d or 3.29.3c client copy
              ({layout} layout; the game data itself is not included in this zip).
            - An account on this server (ask the administrator to create it on Accounts; the account
              name is typed in the game's Email field).
            - Close Path of Exile and its launcher for this copy before installing. Keep a backup of
              your client copy; never start this copy through the official launcher or Steam Play.

            HOW TO INSTALL
            1. Extract this whole zip into a new folder, for example Downloads\LocalExilePack
               (it also works if you extract it directly into your Path of Exile client copy).
            2. Double-click Install-ClientAddons.cmd.
            3. Enter (or drag here) the path to your Path of Exile client folder copy, for example:
                 D:\Games\PathOfExileLocalExile
               The folder must contain your compatible {layout} client data. If the zip is already
               inside that client folder, the installer detects it and needs no path.
               Or run the script from PowerShell in the extracted folder:
                 powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-ClientAddons.ps1 -ClientDir "D:\Games\PathOfExileLocalExile"
            4. The script copies Game.patched.exe, gateway lists, LECE, the client mods (into Mods\) and
               Play-LocalExile.cmd into that folder and clears the old .merged-cache.
            5. In the client folder double-click Play-LocalExile.cmd.
               It starts Game.patched.exe with LECE enabled and
               --patching-server {state.PlayerHost}:{state.RelayListenPort}.

            WITHOUT INSTALLING LECE OR CLIENT MODS
            If you only want the base game, ignore lece\ and client-mods\ and copy Game.patched.exe and
            gateway_list.txt (+ Bundles2\gateway_list.txt for Steam layout) into a copy of your
            compatible client yourself, then run from that client folder:
              Game.patched.exe --patching-server {state.PlayerHost}:{state.RelayListenPort}

            {layoutNote}

            HOSTS FILE
            {hostsSection}

            NOTES
            - Never run Game.exe, the official Path of Exile launcher or Steam Play for this copy:
              they can update and replace the patched files.
            - LECE rebuilds Client\Mods\.merged-cache automatically on first launch; this can take a
              little while. If a mod window or icons are missing, close the game and run
              Play-LocalExile.cmd again, then check logs\lece.log in the client folder.
            - Server-only mods work without LECE; this pack includes LECE so the optional client
              parts shown above work too.
            - To remove LECE and client mods, delete version.dll, LocalExile.ClientHost.dll and
              nativemods-host from the client copy (or restore your clean client backup).
            {skippedBlock}
            """;
    }

    static string BuildPlayerPackReadme(NetworkState state)
    {
        string layout = state.ClientLayout ?? "unknown";
        string build = state.ClientBuild is { Length: > 0 } b ? b : "unknown";
        string supported = state.SupportedBuilds.Length > 0 ? string.Join(", ", state.SupportedBuilds) : "unknown";
        var hosts = new[] { state.PlayerHost, state.GatewayHost }
            .Where(host => host.Length > 0 && !LocalExileConfig.IsIp(host))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string hostsSection = hosts.Length == 0
            ? "Player address is an IP address: no hosts file entry is needed.\n"
            : "If the server address is a name on your LAN/VPN, add these lines to the hosts file on the player's PC\n"
              + "(run the editor as administrator/root):\n\n"
              + string.Join("\n", hosts.Select(host => $"    <server-ip>    {host}")) + "\n\n"
              + "Windows: C:\\Windows\\System32\\drivers\\etc\\hosts\nLinux/macOS: /etc/hosts\n"
              + "Replace <server-ip> with the server's address on your network. A public IP or DNS name can be used\n"
              + "in the address fields on the server instead, with no hosts edit.\n";
        string layoutSection = layout == "Steam"
            ? """
              Steam layout (loose Bundles2 game files)
              1. Close Path of Exile and back up your client folder.
              2. Copy Game.patched.exe into your Path of Exile folder.
              3. Copy gateway_list.txt into your Path of Exile folder (replace the existing one).
              4. Copy Bundles2\gateway_list.txt into the Bundles2 folder of your Path of Exile folder.
              5. Start the game ONLY through the patched executable (see Launch below).
              """
            : """
              Standalone layout (Content.ggpk)
              1. Close Path of Exile and back up your client folder.
              2. Copy Game.patched.exe into your Path of Exile folder.
              3. The standalone client reads gateway_list.txt from inside Content.ggpk. Apply the login address
                 from this pack to your copy of Content.ggpk with LocalExile's Patch tool (in the LocalExile
                 release app folder):
                     GameServer.Patch gateway "<your Path of Exile folder>" --login <player-host>:<login-port>
                 or change gateway_list.txt inside Content.ggpk to that login address with a GGPK tool.
                 A loose gateway_list.txt is not read by a standalone client.
              4. Start the game ONLY through the patched executable (see Launch below).
              """;
        return $"""
            LocalExile player pack
            ======================
            Server player address : {state.PlayerHost}
            Login (gateway list)  : {state.PlayerHost}:{state.LoginPort}
            Gateway (instances)   : {state.GatewayHost}:{state.GatewayPort}
            Patching server       : {state.PlayerHost}:{state.RelayListenPort}
            Client layout         : {layout}
            Server client build   : {build}
            Supported builds      : {supported}

            Requirements
            - A Path of Exile {supported} client with the same layout and data version as the server's client ({layout}, {build}).
              The client data is not in this pack; use your own Path of Exile client copy.
            - An account for you on the server (the server administrator creates it on the Accounts page).
            - Never run the official Path of Exile launcher or Steam Play for this copy: it can update the files and
              replace the patched executable. Start it only through Game.patched.exe as shown below.

            Files
            - Game.patched.exe             LocalExile's patched game executable, trusting this server's login keys.
            - gateway_list.txt             Login server list pointing at {state.PlayerHost}:{state.LoginPort}.
            - Bundles2\gateway_list.txt    The same list inside Bundles2 (Steam layout).
            - README.txt                   This file.

            Layout steps
            {layoutSection}

            Launch
              Game.patched.exe --patching-server {state.PlayerHost}:{state.RelayListenPort}

            The client connects to the patching server first so it skips updating; that address is this server's
            Waypoint Web Patch relay, which forwards to LocalExile's Patch server. If the client data matches the server's
            client version it goes straight to the login screen. Keep the game folder closed to official updaters.

            Hosts file
            {hostsSection}
            Connection ports (TCP)
            - Login   {state.PlayerHost}:{state.LoginPort}
            - Gateway {state.GatewayHost}:{state.GatewayPort}
            - Patch   {state.PlayerHost}:{state.RelayListenPort}
            The server firewall (and router/VPN, if not on the same LAN) must allow these ports.

            In the game login screen choose the LocalExile gateway and sign in with the account name in the Email field.
            """;
    }

    string ReleaseToolPath(string name) => Path.Combine(RepoPath, "app", OperatingSystem.IsWindows() ? name + ".exe" : name);

    ServerOnlyStatus GetServerOnlyStatus()
    {
        bool gameFiles = File.Exists(GameFilesPath) && new FileInfo(GameFilesPath).Length > 0;
        bool constants = File.Exists(ClientConstantsPath);
        bool keys = File.Exists(LoginKeysPath);
        bool gameExe = File.Exists(ServerOnlyGameExe);
        bool patched = File.Exists(ServerOnlyPatchedExe);
        var missing = new List<string>();
        if (!gameFiles) missing.Add("data/game-files.zip");
        if (!keys) missing.Add("data/login-keys.json");
        if (!patched) missing.Add("data/server-only/Game.patched.steam.exe");
        foreach (string tool in new[] { "GameServer.Patch", "GameServer.Gateway", "GameServer.Auth" })
            if (!File.Exists(ReleaseToolPath(tool))) missing.Add("app/" + Path.GetFileName(ReleaseToolPath(tool)));
        string? build = null;
        if (gameExe)
        {
            try { build = ClientLocator.BuildOf(ServerOnlyDir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (string.IsNullOrEmpty(build)) build = null;
        }
        return new(IsServerOnly, missing.Count == 0, gameFiles, constants, keys, gameExe, patched, build,
            gameFiles ? new FileInfo(GameFilesPath).Length : 0, [.. missing], ServerOnlyPatchedExe, ServerOnlyModePath);
    }

    static void ValidateLoginKeysFile(string path)
    {
        if (new FileInfo(path).Length > 16_384) throw new InvalidDataException(L.Text("login-keys.json is too large to be LocalExile login keys."));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(L.Text("login-keys.json is not a LocalExile login key file."));
        foreach (string field in new[] { "dsaP", "dsaQ", "dsaG", "dsaY", "dsaX", "serverStaticPrivate", "clientStaticPublic" })
        {
            if (!document.RootElement.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { Length: > 0 and <= 4096 } hex || !hex.All(Uri.IsHexDigit))
                throw new InvalidDataException(L.Text("login-keys.json is not a LocalExile login key file."));
        }
    }

    static void RestrictSecretFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Makes data/client-constants.json suitable for remote players using the Steam-layout patched client: its local
    /// root hash is zero (no GGPK), so the Patch welcome carries zero 32 bytes; the HNC mask is kept from an existing
    /// file or the release's client_constants SQL, otherwise zeroed (Gateway takes the real mask from client.db).
    /// </summary>
    void EnsureSteamClientConstants()
    {
        string mask = new('0', 128);
        try
        {
            if (File.Exists(ClientConstantsPath))
            {
                using var existing = JsonDocument.Parse(File.ReadAllText(ClientConstantsPath));
                if (existing.RootElement.TryGetProperty("HncMask", out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: >= 2 } hex && hex.Length % 2 == 0 && hex.All(Uri.IsHexDigit))
                    mask = hex;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        if (mask.All(c => c == '0'))
        {
            try
            {
                string sql = Path.Combine(RepoPath, "sql");
                if (Directory.Exists(sql))
                    foreach (string file in Directory.EnumerateFiles(sql, "*client_constants*.sql", SearchOption.AllDirectories))
                    {
                        string text = File.ReadAllText(file);
                        var match = System.Text.RegularExpressions.Regex.Match(text, @"'([0-9A-Fa-f]{128})'");
                        if (match.Success) { mask = match.Groups[1].Value; break; }
                    }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        Directory.CreateDirectory(Path.Combine(RepoPath, "data"));
        string temporary = ClientConstantsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string json = new JsonObject { ["HncMask"] = mask, ["GgpkRootHash"] = new string('0', 64) }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temporary, json);
        File.Move(temporary, ClientConstantsPath, true);
    }

    void WriteServerOnlyMarker()
    {
        Directory.CreateDirectory(ServerOnlyDir);
        string build = GetServerOnlyStatus().GameBuild ?? "";
        string json = new JsonObject { ["layout"] = "Steam", ["clientBuild"] = build, ["preparedAt"] = DateTimeOffset.UtcNow.ToString("O") }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        string temporary = ServerOnlyModePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, ServerOnlyModePath, true);
    }

    async Task<(int Code, string Output)> RunReleaseToolAsync(string tool, IReadOnlyList<string> arguments, CancellationToken stop)
    {
        string file = ReleaseToolPath(tool);
        if (!File.Exists(file)) throw new InvalidOperationException($"The release tool is missing: {file}");
        var lines = new List<string>();
        int code = await ToolProcess.RunAsync(file, arguments, RepoPath, line =>
        {
            lock (lines) { if (lines.Count < 200 && line.Trim().Length > 0) lines.Add(line.Trim()); }
        }, stop, utf8: true).ConfigureAwait(false);
        string output;
        lock (lines) output = string.Join("\n", lines);
        return (code, output);
    }

    async Task CopyWithProgressAsync(string source, string target, string label, CancellationToken stop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        long length = new FileInfo(source).Length, done = 0, last = 0;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
        byte[] buffer = new byte[1 << 20];
        int read;
        while ((read = await input.ReadAsync(buffer, stop).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
            done += read;
            long now = Environment.TickCount64;
            if (now - last >= 150)
            {
                last = now;
                SetProgress(L.Text("Copying {0}: {1:0.#} of {2:0.#} MB", label, done / 1e6, length / 1e6), length > 0 ? (double)done / length : null);
            }
        }
        await output.FlushAsync(stop).ConfigureAwait(false);
    }

    string? ExistingFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string path = Path.GetFullPath(value.Trim());
        if (!File.Exists(path)) throw new InvalidOperationException(L.Text("File not found on the server: {0}", path));
        return path;
    }

    /// <summary>
    /// Imports prepared files for a server that runs LocalExile's servers directly without a game client: game data
    /// extracted from a client, login keys (or an unpatched Game.exe from which the release's Auth tool makes the keys),
    /// and a Steam-layout patched executable (generated from Game.exe or verified against the keys). When everything
    /// needed is present, server-only mode is enabled and servers start directly from app/.
    /// </summary>
    public async Task<WebOperationResult?> ImportServerOnlyAsync(ServerOnlyImportRequest request, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Import server-only files";
        if (!IsRelease)
            return new(false, L.Text("Server-only mode needs a LocalExile release install (not a source checkout)."), Snapshot);
        string? gameFilesSrc, keysSrc, gameExeSrc, patchedSrc;
        try
        {
            gameFilesSrc = ExistingFile(request.GameFilesZipPath);
            keysSrc = ExistingFile(request.LoginKeysPath);
            gameExeSrc = ExistingFile(request.GameExePath);
            patchedSrc = ExistingFile(request.PatchedExePath);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(false, e.Message, Snapshot);
        }
        if (gameFilesSrc is null && keysSrc is null && gameExeSrc is null && patchedSrc is null)
            return new(false, L.Text("Give at least one prepared file path to import."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        var temporaryFiles = new List<string>();
        var temporaryDirs = new List<string>();
        var backups = new List<(string Target, string? Backup, bool Existed)>();
        bool keepChanges = false;
        void BeforeChange(string target)
        {
            if (backups.Any(b => b.Target.Equals(target, StringComparison.OrdinalIgnoreCase))) return;
            if (File.Exists(target))
            {
                string backup = target + ".rollback-" + Guid.NewGuid().ToString("N");
                File.Move(target, backup);
                backups.Add((target, backup, true));
            }
            else
            {
                backups.Add((target, null, false));
            }
        }
        void BackupChange(string target)
        {
            if (backups.Any(b => b.Target.Equals(target, StringComparison.OrdinalIgnoreCase))) return;
            if (File.Exists(target))
            {
                string backup = target + ".rollback-" + Guid.NewGuid().ToString("N");
                File.Copy(target, backup);
                backups.Add((target, backup, true));
            }
            else
            {
                backups.Add((target, null, false));
            }
        }
        void CommitChanges()
        {
            foreach (var (_, backup, _) in backups)
            {
                if (backup is null) continue;
                try { if (File.Exists(backup)) File.Delete(backup); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        void RollbackChanges()
        {
            for (int i = backups.Count - 1; i >= 0; i--)
            {
                var (target, backup, existed) = backups[i];
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    if (existed && backup is not null && File.Exists(backup)) File.Move(backup, target);
                    else if (backup is not null && File.Exists(backup)) File.Delete(backup);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    AppendOutput(L.Text("Could not restore {0}: {1}", target, e.Message));
                }
            }
        }
        try
        {
            if (DirectServersRunning)
                return new(false, L.Text("Stop the LocalExile servers before importing server-only files."), Snapshot);
            var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } || before is { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                return new(false, L.Text("Stop the game and all LocalExile servers before importing server-only files."), before);
            Directory.CreateDirectory(ServerOnlyDir);
            Directory.CreateDirectory(Path.Combine(RepoPath, "data"));
            bool keysChanged = false, gameExeChanged = false;
            var imported = new List<string>();
            string tempName(string target) => target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (gameFilesSrc is not null)
            {
                AppendOutput($"> {title}: game-files.zip from {gameFilesSrc}");
                string temp = tempName(GameFilesPath);
                temporaryFiles.Add(temp);
                SetProgress(L.Text("Copying game-files.zip…"), 0);
                await CopyWithProgressAsync(gameFilesSrc, temp, "game-files.zip", abort.Token).ConfigureAwait(false);
                try
                {
                    using var zip = ZipFile.OpenRead(temp);
                    if (zip.Entries.Count == 0) throw new InvalidDataException(L.Text("game-files.zip is empty."));
                }
                catch (InvalidDataException e)
                {
                    throw new InvalidDataException(L.Text("That file is not a valid game-files.zip: {0}", e.Message));
                }
                BeforeChange(GameFilesPath);
                File.Move(temp, GameFilesPath, true);
                imported.Add("data/game-files.zip");
            }
            if (keysSrc is not null)
            {
                AppendOutput($"> {title}: login-keys.json from {keysSrc}");
                string temp = tempName(LoginKeysPath);
                temporaryFiles.Add(temp);
                await CopyWithProgressAsync(keysSrc, temp, "login-keys.json", abort.Token).ConfigureAwait(false);
                ValidateLoginKeysFile(temp);
                RestrictSecretFile(temp);
                BeforeChange(LoginKeysPath);
                File.Move(temp, LoginKeysPath, true);
                keysChanged = true;
                imported.Add("data/login-keys.json");
            }
            if (gameExeSrc is not null)
            {
                AppendOutput($"> {title}: Game.exe from {gameExeSrc}");
                string temp = tempName(ServerOnlyGameExe);
                temporaryFiles.Add(temp);
                await CopyWithProgressAsync(gameExeSrc, temp, "Game.exe", abort.Token).ConfigureAwait(false);
                var build = await RunReleaseToolAsync("GameServer.Auth", ["build", temp], abort.Token).ConfigureAwait(false);
                if (build.Code != 0)
                    throw new InvalidDataException(L.Text("Game.exe is not a Path of Exile client executable LocalExile runs: {0}", build.Output));
                AppendOutput("Game.exe: " + (build.Output.Length > 0 ? build.Output.Split('\n')[0] : "allowed client build"));
                BeforeChange(ServerOnlyGameExe);
                File.Move(temp, ServerOnlyGameExe, true);
                gameExeChanged = true;
                imported.Add("data/server-only/Game.exe");
            }
            if (!File.Exists(LoginKeysPath) && File.Exists(ServerOnlyGameExe))
            {
                BeforeChange(LoginKeysPath);
                SetProgress(L.Text("Generating login keys with GameServer.Auth…"));
                var gen = await RunReleaseToolAsync("GameServer.Auth", ["keygen", ServerOnlyGameExe], abort.Token).ConfigureAwait(false);
                if (gen.Code != 0 || !File.Exists(LoginKeysPath))
                    throw new InvalidOperationException(L.Text("Generating login keys failed: {0}", gen.Output));
                RestrictSecretFile(LoginKeysPath);
                keysChanged = true;
                AppendOutput("Generated data/login-keys.json from Game.exe.");
                imported.Add("data/login-keys.json (generated)");
            }
            if (patchedSrc is not null)
            {
                if (!File.Exists(LoginKeysPath))
                    throw new InvalidOperationException(L.Text("A patched executable can only be verified with data/login-keys.json; import the matching login-keys.json or Game.exe too."));
                AppendOutput($"> {title}: Game.patched.exe from {patchedSrc}");
                string temp = tempName(ServerOnlyPatchedExe);
                temporaryFiles.Add(temp);
                await CopyWithProgressAsync(patchedSrc, temp, "Game.patched.exe", abort.Token).ConfigureAwait(false);
                var verify = await RunReleaseToolAsync("GameServer.Auth", ["verify-patch", temp], abort.Token).ConfigureAwait(false);
                if (verify.Code != 0)
                    throw new InvalidDataException(L.Text("That Game.patched.exe does not match this folder's login keys. {0}", verify.Output));
                BeforeChange(ServerOnlyPatchedExe);
                File.Move(temp, ServerOnlyPatchedExe, true);
                imported.Add("data/server-only/Game.patched.steam.exe");
            }
            else if (File.Exists(ServerOnlyGameExe) && File.Exists(LoginKeysPath)
                && (gameExeChanged || keysChanged || !File.Exists(ServerOnlyPatchedExe)))
            {
                SetProgress(L.Text("Building the patched Steam-layout executable with GameServer.Auth…"));
                string tmpDir = Path.Combine(ServerOnlyDir, "patch-tmp-" + Guid.NewGuid().ToString("N"));
                temporaryDirs.Add(tmpDir);
                Directory.CreateDirectory(Path.Combine(tmpDir, "Bundles2"));
                File.WriteAllBytes(Path.Combine(tmpDir, "Bundles2", "_.index.bin"), []);
                string tmpOut = Path.Combine(tmpDir, "Game.patched.exe");
                var patch = await RunReleaseToolAsync("GameServer.Auth", ["patch", ServerOnlyGameExe, tmpOut], abort.Token).ConfigureAwait(false);
                if (patch.Code != 0 || !File.Exists(tmpOut))
                    throw new InvalidOperationException(L.Text("Building Game.patched.exe failed: {0}", patch.Output));
                if (new FileInfo(tmpOut).Length != new FileInfo(ServerOnlyGameExe).Length)
                    throw new InvalidDataException(L.Text("The patched executable has a different size from Game.exe."));
                var verify = await RunReleaseToolAsync("GameServer.Auth", ["verify-patch", tmpOut], abort.Token).ConfigureAwait(false);
                if (verify.Code != 0) throw new InvalidOperationException(L.Text("The generated patched executable failed verification: {0}", verify.Output));
                BeforeChange(ServerOnlyPatchedExe);
                File.Move(tmpOut, ServerOnlyPatchedExe, true);
                imported.Add("data/server-only/Game.patched.steam.exe (generated)");
                AppendOutput("Generated a Steam-layout Game.patched.exe from Game.exe and the login keys.");
            }
            else if (keysChanged && File.Exists(ServerOnlyPatchedExe))
            {
                var verify = await RunReleaseToolAsync("GameServer.Auth", ["verify-patch", ServerOnlyPatchedExe], abort.Token).ConfigureAwait(false);
                if (verify.Code != 0)
                {
                    BeforeChange(ServerOnlyPatchedExe);
                    File.Delete(ServerOnlyPatchedExe);
                    AppendOutput("The existing Game.patched.exe was made for other keys and was removed; import Game.exe or a matching patched executable.");
                }
            }
            BackupChange(ClientConstantsPath);
            EnsureSteamClientConstants();
            var status = GetServerOnlyStatus();
            if (status.Ready)
            {
                BeforeChange(ServerOnlyModePath);
                WriteServerOnlyMarker();
                imported.Add("server-only mode enabled");
            }
            else if (File.Exists(ServerOnlyModePath))
            {
                BeforeChange(ServerOnlyModePath);
                File.Delete(ServerOnlyModePath);
            }
            keepChanges = true;
            AppendOutput($"> {title}: " + (imported.Count > 0 ? "imported " + string.Join(", ", imported) : "nothing changed"));
            string detail = string.Join(", ", imported);
            if (status.Ready)
            {
                Audit.Write(user, null, "serveronly:import", "ok", detail);
                return new(true, L.Text("Server-only mode is ready. No game client is needed on this server; start the servers from Overview & control."), Snapshot);
            }
            Audit.Write(user, null, "serveronly:import", "ok", "incomplete: " + detail);
            return new(false, L.Text("Files imported, but server-only mode is not ready. Missing: {0}", string.Join(", ", status.Missing)), Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            Audit.Write(user, null, "serveronly:import", "cancelled", title);
            return new(false, L.Text("Import cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "serveronly:import", "failed", title);
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            if (keepChanges) CommitChanges();
            else RollbackChanges();
            foreach (string file in temporaryFiles)
                try { if (File.Exists(file)) File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            foreach (string dir in temporaryDirs)
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    public async Task<WebOperationResult?> EnableServerOnlyAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!IsRelease) return new(false, L.Text("Server-only mode needs a LocalExile release install."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        if (!await EnterAsync(L.Text("Enable server-only mode")).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            var inspection = await InspectWithinGateAsync(cancellation).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } || before is { GameRunning: true } || DirectServersRunning)
                return new(false, L.Text("Stop the game and all LocalExile servers before enabling server-only mode."), before);
            EnsureSteamClientConstants();
            var status = GetServerOnlyStatus();
            if (!status.Ready) return new(false, L.Text("Server-only mode is not ready. Missing: {0}", string.Join(", ", status.Missing)), before);
            WriteServerOnlyMarker();
            AppendOutput("Server-only mode enabled: LocalExile servers will run directly from app/ without a game client.");
            Audit.Write(user, null, "serveronly:enable", "ok", status.GameBuild ?? "");
            return new(true, L.Text("Server-only mode is enabled. Start the servers from Overview & control."), before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        {
            AppendOutput($"Enable server-only mode failed: {e.Message}");
            Audit.Write(user, null, "serveronly:enable", "failed", "Enable server-only mode");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    public async Task<WebOperationResult?> DisableServerOnlyAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!IsRelease) return new(false, L.Text("This is not a LocalExile release install."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        if (!await EnterAsync(L.Text("Turn off server-only mode")).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        try
        {
            var inspection = await InspectWithinGateAsync(cancellation).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } || before is { GameRunning: true } || DirectServersRunning)
                return new(false, L.Text("Stop the game and all LocalExile servers before turning off server-only mode."), before);
            bool existed = File.Exists(ServerOnlyModePath);
            if (existed) File.Delete(ServerOnlyModePath);
            AppendOutput("Server-only mode turned off; prepared files are kept.");
            Audit.Write(user, null, "serveronly:disable", "ok", existed ? "disabled" : "was not enabled");
            return new(true, L.Text("Server-only mode is off. Prepared files are kept; use Install & setup for the normal client setup."), before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Audit.Write(user, null, "serveronly:disable", "failed", "Disable server-only mode");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    static string? ToolVersion(string command, params string[] arguments)
    {
        try
        {
            var result = ToolProcess.AskAsync(command, arguments).GetAwaiter().GetResult();
            return result is { Code: 0 } ok
                ? ok.Output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Which tools the panel and LocalExile's adapter need, what is present and what this page can install itself.</summary>
    public Task<ToolsStatus> ToolsStatusAsync(CancellationToken cancellation = default) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        var list = new List<ToolStatus>();
        string pwsh = Platform.PowerShell;
        bool pwshReady = OperatingSystem.IsWindows() || pwsh != "pwsh";
        list.Add(new("pwsh", "PowerShell 7", pwshReady, pwshReady ? pwsh : null,
            pwshReady ? ToolVersion(pwsh, "-NoLogo", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()") : null,
            CanInstallTools && !pwshReady, L.Text("Runs LocalExile's adapter: Overview, Accounts, Backups, Modules, Leagues and Mods.")));
        string? node = Platform.OnPath("node");
        list.Add(new("node", "Node.js", node is not null, node, node is null ? null : ToolVersion(node, "--version"),
            CanInstallTools && node is null, L.Text("Used by adapter checks and bundle decompression (release zips also include Tools/node).")));
        string? pythonPath = Platform.OnPath(Platform.Python);
        list.Add(new("python", "Python 3", pythonPath is not null, pythonPath, pythonPath is null ? null : ToolVersion(pythonPath, "--version"),
            false, L.Text("System package, for example: sudo apt install -y python3")));
        string? git = Platform.OnPath("git");
        list.Add(new("git", "Git", git is not null, git, git is null ? null : ToolVersion(git, "--version"),
            false, L.Text("System package, for example: sudo apt install -y git (needed for source checkouts and version checks)")));
        return new ToolsStatus(ToolsDirectory, CanInstallTools, [.. list]);
    }, cancellation);

    /// <summary>Downloads and installs one tool (PowerShell 7 or Node.js) into the panel data folder on 64-bit Linux.
    /// Only official GitHub PowerShell / nodejs.org Node releases are used and their published SHA-256 is checked before
    /// extraction; no root is needed and no system package is changed. Python and Git are left to the system package manager.</summary>
    public async Task<WebOperationResult?> InstallToolAsync(string tool, string? actor = null, CancellationToken cancellation = default)
    {
        if (!CanInstallTools)
            return new(false, L.Text("Installing tools from the panel is available on 64-bit Linux servers. On Windows PowerShell is built in; install Node.js, Python and Git with their normal installers."), Snapshot);
        if (tool is not ("pwsh" or "node")) return new(false, L.Text("Unknown tool."), Snapshot);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = tool == "pwsh" ? "Install PowerShell 7" : "Install Node.js";
        string displayTitle = L.Text(title);
        if (!await EnterAsync(displayTitle).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        string staging = Path.Combine(ToolsDirectory, ".install-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(ToolsDirectory);
            Directory.CreateDirectory(staging);
            string archive = Path.Combine(staging, "download.tar.gz");
            string extract = Path.Combine(staging, "extract");
            Directory.CreateDirectory(extract);
            AppendOutput($"> {title}");
            string versionLine;
            if (tool == "pwsh")
            {
                SetProgress(L.Text("Looking up the latest PowerShell release…"), force: true);
                using var http = CreateToolHttpClient();
                using var releaseResponse = await http.GetAsync(ToolDownloads.PowerShellLatest, abort.Token).ConfigureAwait(false);
                releaseResponse.EnsureSuccessStatusCode();
                var (release, error) = ToolDownloads.PowerShellAsset(await releaseResponse.Content.ReadAsStringAsync(abort.Token).ConfigureAwait(false));
                if (release is null) throw new InvalidOperationException(error ?? "PowerShell release not found.");
                using var hashResponse = await GitHubDownload.GetAsync(http, release.HashUrl, abort.Token).ConfigureAwait(false);
                hashResponse.EnsureSuccessStatusCode();
                string sums = ToolDownloads.DecodeText(await hashResponse.Content.ReadAsByteArrayAsync(abort.Token).ConfigureAwait(false));
                string expected = ToolDownloads.FindSha256(sums, release.FileName)
                    ?? throw new InvalidDataException(L.Text("PowerShell release {0} has no SHA-256 for {1}.", release.Version, release.FileName));
                await DownloadToolAsync(http, release.AssetUrl, archive, release.FileName, expected, $"PowerShell {release.Version}", abort.Token).ConfigureAwait(false);
                SetProgress(L.Text("Extracting PowerShell 7…"), force: true);
                // The PowerShell tarball has pwsh and Modules/ at its root, so nothing is stripped.
                await ExtractTarGzAsync(archive, extract, abort.Token).ConfigureAwait(false);
                string executable = Path.Combine(extract, "pwsh");
                if (!File.Exists(executable)) throw new InvalidDataException(L.Text("The PowerShell archive did not contain pwsh."));
                EnsureToolExecutable(executable);
                ReplaceToolDirectory(extract, ToolsPwshDirectory, staging);
                PrependPath(ToolsPwshDirectory);
                versionLine = ToolVersion(Path.Combine(ToolsPwshDirectory, "pwsh"), "-NoLogo", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()") ?? release.Version;
            }
            else
            {
                SetProgress(L.Text("Looking up the latest Node.js release…"), force: true);
                using var http = CreateToolHttpClient();
                string sums = await http.GetStringAsync(ToolDownloads.NodeLatestSums, abort.Token).ConfigureAwait(false);
                var download = ToolDownloads.NodeLinuxX64(sums) ?? throw new InvalidOperationException(L.Text("The Node.js download index has no linux-x64 archive."));
                await DownloadToolAsync(http, download.Url, archive, download.FileName, download.Sha256, $"Node.js {download.Version}", abort.Token).ConfigureAwait(false);
                SetProgress(L.Text("Extracting Node.js…"), force: true);
                // The Node.js tarball has one top-level folder (node-v<version>-linux-x64/): strip it.
                await ExtractTarGzAsync(archive, extract, abort.Token, stripComponents: 1).ConfigureAwait(false);
                string executable = Path.Combine(extract, "bin", "node");
                if (!File.Exists(executable)) throw new InvalidDataException(L.Text("The Node.js archive did not contain bin/node."));
                EnsureToolExecutable(executable);
                ReplaceToolDirectory(extract, ToolsNodeDirectory, staging);
                string nodeBin = Path.Combine(ToolsNodeDirectory, "bin");
                PrependPath(nodeBin);
                versionLine = ToolVersion(Path.Combine(nodeBin, "node"), "--version") ?? download.Version;
            }
            AppendOutput($"{title}: installed {versionLine} in {(tool == "pwsh" ? ToolsPwshDirectory : ToolsNodeDirectory)}");
            Audit.Write(user, null, "tools:install", "ok", $"{tool} {versionLine}");
            return new(true, L.Text("{0} installed ({1}). The panel uses it immediately and on later starts.", displayTitle, versionLine), Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled; nothing was installed.");
            Audit.Write(user, null, "tools:install", "cancelled", title);
            return new(false, L.Text("Installation cancelled; nothing was installed."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException or TaskCanceledException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "tools:install", "failed", $"{title}: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    async Task DownloadToolAsync(HttpClient http, string url, string archive, string fileName, string expectedSha256, string label, CancellationToken stop)
    {
        SetProgress(L.Text("Downloading {0}…", label), 0, force: true);
        using var response = await GitHubDownload.GetAsync(http, url, stop).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? 0, done = 0, last = 0;
        await using (var source = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false))
        await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
        {
            byte[] buffer = new byte[1 << 20];
            int read;
            while ((read = await source.ReadAsync(buffer, stop).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
                done += read;
                long now = Environment.TickCount64;
                if (now - last >= 150)
                {
                    last = now;
                    SetProgress(total > 0
                            ? L.Text("Downloading {0}: {1:0.#} of {2:0.#} MB", label, done / 1e6, total / 1e6)
                            : L.Text("Downloading {0}: {1:0.#} MB", label, done / 1e6),
                        total > 0 ? (double)done / total : null);
                }
            }
            await file.FlushAsync(stop).ConfigureAwait(false);
        }
        string actual = await LocalExileReleases.FileHashAsync(archive, stop).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The downloaded {fileName} does not match its published SHA-256; nothing was installed.");
        AppendOutput($"Downloaded {label} ({done / 1e6:0.#} MB); SHA-256 matches.");
    }

    /// <summary>HttpClient for the panel's own tool downloads: a 15-minute overall timeout, since the official archives are
    /// tens of megabytes, and the same user agent the rest of the panel sends to GitHub and nodejs.org.</summary>
    static HttpClient CreateToolHttpClient() =>
        GitHubHttp.CreateClient("Waypoint-Web", TimeSpan.FromMinutes(15));

    async Task ExtractTarGzAsync(string archive, string target, CancellationToken stop, int stripComponents = 0)
    {
        string tar = Platform.OnPath("tar") ?? throw new InvalidOperationException(L.Text("The server has no tar program; install tar (for example: sudo apt install -y tar)."));
        var info = new ProcessStartInfo(tar) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ToolsDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-xzf", archive, "-C", target }) info.ArgumentList.Add(argument);
        if (stripComponents > 0) info.ArgumentList.Add($"--strip-components={stripComponents}");
        using var process = Process.Start(info) ?? throw new InvalidOperationException(L.Text("Could not start tar."));
        using var registration = stop.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(stop);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(stop);
        await process.WaitForExitAsync(stop).ConfigureAwait(false);
        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(L.Text("Extracting the archive failed (tar exit {0}): {1}", process.ExitCode, (error.Length > 0 ? error : output).Trim()));
    }

    static void EnsureToolExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.UserRead);
    }

    static void ReplaceToolDirectory(string source, string target, string staging)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string? old = null;
        if (Directory.Exists(target))
        {
            old = Path.Combine(staging, "old");
            Directory.Move(target, old);
        }
        try { Directory.Move(source, target); }
        catch
        {
            if (old is not null && !Directory.Exists(target)) Directory.Move(old, target);
            throw;
        }
        if (old is not null && Directory.Exists(old))
        {
            try { Directory.Delete(old, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    async Task<WebInspection> InspectWithinGateAsync(CancellationToken cancel)
    {
        if (!HasLocalExile)
        {
            Snapshot = null;
            return new(false, null, L.Text("LocalExile is not installed in this folder yet. Open Install & setup to download a release."));
        }
        if (!PowerShellAvailable)
        {
            InspectError = PowerShellMissingMessage;
            return new(false, null, InspectError);
        }
        try
        {
            var result = await _client.RunAsync(Settings, "Inspect", cancellation: cancel).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            InspectError = result.Ok ? null : result.Message;
            if (!result.Ok || result.Snapshot is null)
                return new(false, result.Snapshot, InspectError ?? L.Text("Could not check whether the game and servers are stopped."));
            return new(true, result.Snapshot, null);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            InspectError = e.Message;
            return new(false, null, e.Message);
        }
    }

    bool DirectServersRunning => _directServers.Any(s => !SafeHasExited(s.Process));

    static string InspectFailedMessage => L.Text("Could not check whether the game and servers are stopped.");

    string GatewayBinaryPath()
    {
        if (IsRelease) return ReleaseToolPath("GameServer.Gateway");
        return Path.Combine(RepoPath, "src", "GameServer.Gateway", "bin", "Debug", "net10.0", "GameServer.Gateway.dll");
    }

    bool HasGatewayLauncherHooks()
    {
        if (IsRelease) return true;
        try
        {
            string live = Path.Combine(RepoPath, "scripts", "dev", "live.ps1");
            return File.Exists(live) && File.ReadAllText(live).Contains("[switch]$Stop", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Runs the built Gateway in one of its short listing modes and returns standard output. The same temporary
    /// folder isolation as desktop Waypoint is used on Linux, and the process is killed on timeout or cancellation.</summary>
    async Task<string> AskGatewayAsync(string[] arguments, CancellationToken stop)
    {
        string path = GatewayBinaryPath();
        if (!File.Exists(path)) throw new FileNotFoundException(L.Text("The Gateway is not built yet. Start the servers once so it is built."), path);
        if (!HasGatewayLauncherHooks())
            throw new InvalidOperationException(L.Text("This checkout is older than the launcher hooks, so its Gateway cannot list data for tools."));
        await _gatewayAskGate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            bool dll = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            var info = new ProcessStartInfo(dll ? "dotnet" : path)
            {
                WorkingDirectory = RepoPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (dll) info.ArgumentList.Add(Path.GetFullPath(path));
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            if (!OperatingSystem.IsWindows())
            {
                string temp = Path.Combine(Options.DataDirectory, "gateway-questions");
                Directory.CreateDirectory(temp);
                info.Environment["TMPDIR"] = temp;
            }
            using var process = Process.Start(info) ?? throw new InvalidOperationException(L.Text("Could not start the Gateway."));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(150));
            try
            {
                Task<string> outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                Task<string> errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                string output = await outputTask.ConfigureAwait(false);
                string error = await errorTask.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    string detail = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
                    throw new InvalidOperationException(L.Text("GameServer.Gateway {0} exited with {1}{2}", string.Join(" ", arguments), process.ExitCode,
                        detail.Length > 0 ? ": " + detail : ""));
                }
                return output;
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                if (stop.IsCancellationRequested) throw;
                throw new TimeoutException(L.Text("The Gateway did not answer in time."));
            }
        }
        finally { _gatewayAskGate.Release(); }
    }

    /// <summary>The Gateway's chat commands from its <c>commands</c> listing mode, cached until the Gateway build changes.</summary>
    public async Task<WebCommandCatalog> GatewayCommandsAsync(bool refresh = false, CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new([], DateTime.MinValue, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        string path = GatewayBinaryPath();
        if (!File.Exists(path)) return new([], DateTime.MinValue, L.Text("The Gateway is not built yet. Start the servers once so it is built."));
        DateTime built = File.GetLastWriteTimeUtc(path);
        if (!HasGatewayLauncherHooks() || !GatewayMetadata.HasMethod(path, "CommandUsages"))
            return new([], built, L.Text("This Gateway cannot list its commands yet: update LocalExile, then play or start the servers once to build it."));
        string stamp = $"{path}|{built.Ticks}";
        if (!refresh && _commands is { } cached && _commandsStamp == stamp) return cached;
        try
        {
            string output = await AskGatewayAsync(["commands"], cancellation).ConfigureAwait(false);
            var catalog = new WebCommandCatalog([.. GatewayCommandListing.Parse(output).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)], built, null);
            _commands = catalog;
            _commandsStamp = stamp;
            return catalog;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
            or JsonException or TimeoutException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            return new([], built, e.Message);
        }
    }

    /// <summary>The UTC day's Labyrinth layouts from the Gateway's <c>labyrinth</c> listing mode, cached per build and day.</summary>
    public async Task<WebLabResult> LabyrinthAsync(DateOnly day, bool refresh = false, CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(null, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        string path = GatewayBinaryPath();
        if (!File.Exists(path)) return new(null, L.Text("The Gateway is not built yet. Start the servers once so it is built."));
        DateTime built = File.GetLastWriteTimeUtc(path);
        bool listable = GatewayMetadata.HasTypeMethod(path, "LabyrinthDay", "Listing");
        if (!listable && HasGatewayLauncherHooks())
        {
            var commands = await GatewayCommandsAsync(cancellation: cancellation).ConfigureAwait(false);
            listable = commands.Error is null && LabLayoutParser.HasDateLayouts(commands.Commands);
        }
        if (!HasGatewayLauncherHooks() || !listable)
            return new(null, L.Text("This Gateway cannot list the Labyrinth's layouts yet: update LocalExile, then play or start the servers once to build it."));
        string stamp = $"{path}|{built.Ticks}|{day:yyyy-MM-dd}";
        if (!refresh && _labDay is { } cached && _labStamp == stamp) return new(cached);
        try
        {
            string output = await AskGatewayAsync(["labyrinth", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)], cancellation).ConfigureAwait(false);
            var parsed = LabLayoutParser.Parse(output);
            if (parsed.Tiers.Count == 0) return new(null, L.Text("This Gateway returned no Labyrinth layouts."));
            _labDay = parsed;
            _labStamp = stamp;
            return new(parsed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
            or JsonException or TimeoutException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            return new(null, e.Message);
        }
    }

    /// <summary>Whether the Gateway's item crafter listing mode and the Waypoint Tools mod are available for giving items.</summary>
    public Task<WebCrafterStatus> CrafterStatusAsync(CancellationToken cancellation = default) => Task.Run(() =>
    {
        if (!HasLocalExile)
            return new WebCrafterStatus(false, false, false, false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        string path = GatewayBinaryPath();
        bool built = File.Exists(path);
        bool installed = WaypointToolsMod.Installed(RepoPath);
        bool loaded = installed && WaypointToolsMod.Loaded(RepoPath, "item_give");
        string? error = !built ? L.Text("The Gateway is not built yet. Start the servers once so it is built.")
            : !HasGatewayLauncherHooks() ? L.Text("This checkout is older than the launcher hooks, so its Gateway cannot list data for tools.")
            : !GatewayMetadata.HasType(path, "ItemCrafter") ? L.Text("This Gateway cannot list the item crafter catalog yet: update LocalExile, then play or start the servers once to build it.")
            : null;
        return new WebCrafterStatus(error is null, built, installed, loaded, error);
    }, cancellation);

    /// <summary>The Gateway's item crafter catalog (<c>GameServer.Gateway crafter</c>): item classes, bases, modifier
    /// pools, stat descriptions, rare-name words, uniques, sources and quality types. Cached until the Gateway build changes.
    /// The first read can take tens of seconds while the Gateway loads its data and mods.</summary>
    public async Task<WebCrafterCatalogResult> CrafterCatalogAsync(bool refresh = false, CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(null, DateTime.MinValue, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        string path = GatewayBinaryPath();
        if (!File.Exists(path)) return new(null, DateTime.MinValue, L.Text("The Gateway is not built yet. Start the servers once so it is built."));
        DateTime built = File.GetLastWriteTimeUtc(path);
        if (!HasGatewayLauncherHooks() || !GatewayMetadata.HasType(path, "ItemCrafter"))
            return new(null, built, L.Text("This Gateway cannot list the item crafter catalog yet: update LocalExile, then play or start the servers once to build it."));
        string stamp = $"{path}|{built.Ticks}";
        if (!refresh && _crafterCatalog is { } cached && _crafterStamp == stamp) return new(cached, built);
        try
        {
            string output = await AskGatewayAsync(["crafter"], cancellation).ConfigureAwait(false);
            var catalog = await Task.Run(() => CrafterCatalog.Parse(output), cancellation).ConfigureAwait(false);
            if (catalog.Bases.Count == 0) return new(null, built, L.Text("This Gateway returned no item crafter catalog."));
            _crafterCatalog = catalog;
            _crafterStamp = stamp;
            return new(catalog, built);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
            or JsonException or TimeoutException or System.ComponentModel.Win32Exception or ArgumentException or FormatException)
        {
            return new(null, built, e.Message);
        }
    }

    static readonly HashSet<string> ItemSpecKeys = new(StringComparer.Ordinal)
    {
        "base", "unique", "foulborn", "rarity", "itemLevel", "quality", "qualityType", "identified", "states", "name", "sockets", "mods", "gem",
    };

    static readonly HashSet<string> ItemSpecRarities = new(StringComparer.Ordinal) { "normal", "magic", "rare", "unique" };

    /// <summary>Validates the <c>/item_give</c> JSON argument before the Waypoint Tools mod sees it: allowed fields only,
    /// bounded sizes and simple value checks. Returns an error message, or null with the parsed object.</summary>
    internal static string? ValidateItemSpec(string? spec, out JsonObject? item)
    {
        item = null;
        if (string.IsNullOrWhiteSpace(spec)) return L.Text("The crafted item is empty.");
        if (spec.Length > 262_144) return L.Text("The crafted item is too large.");
        try
        {
            if (JsonNode.Parse(spec) is not JsonObject root) return L.Text("The crafted item must be a JSON object.");
            foreach (var pair in root)
                if (!ItemSpecKeys.Contains(pair.Key)) return L.Text("The crafted item has an unsupported field '{0}'.", pair.Key);
            if (root["base"] is not JsonValue baseValue || !baseValue.TryGetValue(out string? baseId)
                || string.IsNullOrWhiteSpace(baseId) || baseId.Length > 512)
                return L.Text("The crafted item has no valid base.");
            if (root["states"] is { } states)
            {
                if (states is not JsonArray stateArray || stateArray.Count > 32) return L.Text("The crafted item has invalid states.");
                foreach (var state in stateArray)
                    if (state is not JsonValue stv || !stv.TryGetValue(out string? stateText)
                        || string.IsNullOrWhiteSpace(stateText) || stateText.Length > 64)
                        return L.Text("The crafted item has an invalid state.");
            }
            if (root["gem"] is not null)
            {
                foreach (var key in root.Select(p => p.Key))
                    if (key is not ("base" or "quality" or "states" or "gem"))
                        return L.Text("The crafted item has an unsupported field '{0}'.", key);
                if (root["quality"] is { } gemQuality
                    && (gemQuality is not JsonValue gqv || !gqv.TryGetValue(out int gemQualityValue) || gemQualityValue is < 0 or > GemCrafting.CorruptedQuality))
                    return L.Text("The crafted gem's quality must be between 0 and 23.");
                if (root["gem"] is not JsonObject gemObject) return L.Text("The crafted gem is invalid.");
                foreach (var key in gemObject.Select(p => p.Key))
                    if (key is not ("level" or "variant" or "imbued")) return L.Text("The crafted gem is invalid.");
                if (gemObject["level"] is { } gemLevel && (gemLevel is not JsonValue glv || !glv.TryGetValue(out int levelValue) || levelValue is < 1 or > 100))
                    return L.Text("The crafted gem is invalid.");
                if (gemObject["variant"] is { } gemVariant && (gemVariant is not JsonValue gvv || !gvv.TryGetValue(out int variantValue) || variantValue < 0))
                    return L.Text("The crafted gem is invalid.");
                if (gemObject["imbued"] is { } gemImbued && (gemImbued is not JsonValue giv || !giv.TryGetValue(out string? imbued)
                    || string.IsNullOrWhiteSpace(imbued) || imbued.Length > 512))
                    return L.Text("The crafted gem is invalid.");
                item = root;
                return null;
            }
            if (root["rarity"] is not JsonValue rarityValue || !rarityValue.TryGetValue(out string? rarity)
                || !ItemSpecRarities.Contains(rarity))
                return L.Text("The crafted item has no valid rarity.");
            bool hasUnique = root["unique"] is not null;
            if (rarity == "unique")
            {
                if (root["unique"] is not JsonValue uniqueValue || !uniqueValue.TryGetValue(out string? uniqueName)
                    || string.IsNullOrWhiteSpace(uniqueName) || uniqueName.Length > 256)
                    return L.Text("A unique item needs a unique name.");
            }
            else if (hasUnique) return L.Text("Only a unique item can name a unique.");
            if (root["foulborn"] is { } foulborn && (foulborn is not JsonValue fv || !fv.TryGetValue(out bool _)))
                return L.Text("The crafted item has an invalid foulborn flag.");
            if (root["identified"] is { } identified && (identified is not JsonValue iv || !iv.TryGetValue(out bool _)))
                return L.Text("The crafted item has an invalid identified flag.");
            if (root["itemLevel"] is { } level && (level is not JsonValue lv || !lv.TryGetValue(out int itemLevel) || itemLevel is < 1 or > 100))
                return L.Text("The crafted item's item level must be between 1 and 100.");
            if (root["quality"] is { } quality && (quality is not JsonValue qv || !qv.TryGetValue(out int qualityValue) || qualityValue is < 0 or > 100))
                return L.Text("The crafted item's quality must be between 0 and 100.");
            if (root["qualityType"] is { } qualityType && (qualityType is not JsonValue qtv || !qtv.TryGetValue(out string? qt) || qt.Length > 128))
                return L.Text("The crafted item has an invalid quality type.");
            if (root["sockets"] is { } sockets && (sockets is not JsonValue sv || !sv.TryGetValue(out string? socketText) || socketText.Length > 256))
                return L.Text("The crafted item has an invalid socket layout.");
            if (root["name"] is { } name)
            {
                if (name is not JsonArray nameArray || nameArray.Count != 2) return L.Text("The crafted item has an invalid rare name.");
                foreach (var part in nameArray)
                    if (part is not JsonValue nv || !nv.TryGetValue(out uint _)) return L.Text("The crafted item has an invalid rare name.");
            }
            if (root["mods"] is { } mods)
            {
                if (mods is not JsonArray modArray || modArray.Count > 64) return L.Text("The crafted item has invalid modifiers.");
                foreach (var modNode in modArray)
                {
                    if (modNode is not JsonObject modObj || modObj.Count is < 2 or > 3) return L.Text("The crafted item has an invalid modifier.");
                    foreach (var key in modObj.Select(p => p.Key))
                        if (key is not ("id" or "section" or "values")) return L.Text("A crafted modifier has an unsupported field '{0}'.", key);
                    if (modObj["id"] is not JsonValue idValue || !idValue.TryGetValue(out string? id)
                        || string.IsNullOrWhiteSpace(id) || id.Length > 128)
                        return L.Text("A crafted modifier has no valid ID.");
                    if (modObj["section"] is not JsonValue sectionValue || !sectionValue.TryGetValue(out string? section)
                        || string.IsNullOrWhiteSpace(section) || section.Length > 32 || section.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                        return L.Text("A crafted modifier has an invalid section.");
                    if (modObj["values"] is { } values)
                    {
                        if (values is not JsonArray valueArray || valueArray.Count > 32) return L.Text("A crafted modifier has invalid values.");
                        foreach (var value in valueArray)
                            if (value is not JsonValue vv || !vv.TryGetValue(out int _)) return L.Text("A crafted modifier has an invalid value.");
                    }
                }
            }
            item = root;
            return null;
        }
        catch (JsonException) { return L.Text("The crafted item is not valid JSON."); }
    }

    /// <summary>Gives a crafted item to the character in the running game through the Waypoint Tools mod. The item spec
    /// is validated here (allowed fields, bounded sizes) and the mod's file protocol is used; nothing is sent over the
    /// network. The page asks for a server-side confirmation before calling this.</summary>
    public async Task<WebItemGiveResult> GiveCraftedItemAsync(string spec, string summary, string? actor = null, CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        if (ValidateItemSpec(spec, out _) is { } invalid) return new(false, invalid);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string cleanSummary = string.Join(' ', (summary ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (cleanSummary.Length > 240) cleanSummary = cleanSummary[..240];
        if (cleanSummary.Length == 0) cleanSummary = L.Text("crafted item");
        if (!WaypointToolsMod.Installed(RepoPath))
        {
            string missing = L.Text("Give item needs the Waypoint Tools mod: install it from the Mods page, turn it on, and have a character in an area in the running game.");
            Audit.Write(user, null, "item:give", "failed", $"{cleanSummary} (Waypoint Tools not installed)");
            return new(false, missing);
        }
        if (!WaypointToolsMod.Loaded(RepoPath, "item_give"))
        {
            string notLoaded = L.Text("Give item uses the Waypoint Tools mod, and no running game has it loaded. Play, turn it on in Mods if it is off, enter an area with a character, then give the item again.");
            Audit.Write(user, null, "item:give", "failed", $"{cleanSummary} (Waypoint Tools not loaded)");
            return new(false, notLoaded);
        }
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text("Give item")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."));
        try
        {
            AppendOutput($"> Give item: {cleanSummary}");
            var answer = await WaypointToolsMod.GiveItemAsync(RepoPath, spec, character: null, TimeSpan.FromSeconds(35), cancellation).ConfigureAwait(false);
            Audit.Write(user, null, "item:give", answer.Ok ? "ok" : "failed", answer.Ok ? cleanSummary : $"{cleanSummary}: {answer.Message}");
            AppendOutput(answer.Ok ? $"Give item: done: {answer.Message}" : $"Give item: failed: {answer.Message}");
            return new(answer.Ok, answer.Message);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "item:give", "cancelled", cleanSummary);
            AppendOutput("Give item: cancelled");
            return new(false, L.Text("Giving the item was cancelled."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException
            or TimeoutException or InvalidDataException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            Audit.Write(user, null, "item:give", "failed", $"{cleanSummary}: {e.Message}");
            AppendOutput($"Give item: failed: {e.Message}");
            return new(false, e.Message);
        }
        finally { Leave(); }
    }

    string CraftedStoreFile(WebCraftedStore store) => Path.Combine(SettingsStore.DataDirectory, store switch
    {
        WebCraftedStore.Unique => "unique-crafted-items.json",
        WebCraftedStore.Gem => "gem-crafted-items.json",
        _ => "crafted-items.json",
    });

    static List<CraftedItem>? ReadCraftedStore(string file, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(file)) return [];
            var items = JsonSerializer.Deserialize<List<CraftedItem>>(File.ReadAllText(file), CraftedStoreJson) ?? [];
            return [.. items.Where(i => i is not null && !string.IsNullOrWhiteSpace(i.Base) && !string.IsNullOrWhiteSpace(i.Key))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            error = e.Message;
            return null;
        }
    }

    static void WriteCraftedStore(string file, List<CraftedItem> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, CraftedStoreJson));
        File.Move(temp, file, overwrite: true);
    }

    public Task<WebCraftedItemsResult> CraftedItemsAsync(bool unique, CancellationToken cancellation = default) =>
        CraftedItemsAsync(unique ? WebCraftedStore.Unique : WebCraftedStore.Item, cancellation);

    /// <summary>The panel's saved crafted items for one tab (rare/magic items, unique items or gems), stored in the panel's
    /// own data folder (<c>data/crafted-items.json</c>, <c>data/unique-crafted-items.json</c> or
    /// <c>data/gem-crafted-items.json</c>). Read-only and safe while the game or servers run.</summary>
    public async Task<WebCraftedItemsResult> CraftedItemsAsync(WebCraftedStore store, CancellationToken cancellation = default)
    {
        string file = CraftedStoreFile(store);
        await _craftedStoreGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var items = ReadCraftedStore(file, out string? error);
            if (items is null) return new([], L.Text("The saved items could not be read: {0}", error ?? ""));
            return new(items.OrderByDescending(i => i.Saved).Take(500).ToList());
        }
        finally { _craftedStoreGate.Release(); }
    }

    public Task<WebOperationResult?> SaveCraftedItemAsync(CraftedItem? item, bool unique, string? actor = null, CancellationToken cancellation = default) =>
        SaveCraftedItemAsync(item, unique ? WebCraftedStore.Unique : WebCraftedStore.Item, actor, cancellation);

    /// <summary>Saves (or overwrites by Key) one crafted item in the panel's saved-item library. The item JSON is validated
    /// with the same allowed-field and bounds rules as giving.</summary>
    public async Task<WebOperationResult?> SaveCraftedItemAsync(CraftedItem? item, WebCraftedStore store, string? actor = null, CancellationToken cancellation = default)
    {
        if (item is null) return new(false, L.Text("The crafted item is empty."), Snapshot);
        if (ValidateItemSpec(item.Spec(), out _) is { } invalid) return new(false, invalid, Snapshot);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 64 || !item.Key.All(Uri.IsHexDigit))
            item.Key = Guid.NewGuid().ToString("N");
        item.Label = (item.Label ?? "").Trim();
        if (item.Label.Length > 80) item.Label = item.Label[..80];
        string summary = string.IsNullOrWhiteSpace(item.Label)
            ? store switch
            {
                WebCraftedStore.Gem => $"{item.Base} (gem, level {item.Gem?.Level ?? 1})",
                WebCraftedStore.Unique => item.Foulborn ? $"Foulborn {item.Unique ?? item.Base}" : item.Unique ?? item.Base,
                _ => item.Base,
            }
            : item.Label;
        string detail = store == WebCraftedStore.Gem
            ? $"{summary} (gem, level {item.Gem?.Level ?? 1}, {item.Quality}% quality)"
            : $"{summary} ({(store == WebCraftedStore.Unique ? "unique" : item.Rarity)}, ilvl {item.ItemLevel}, {item.Mods.Count} mods)";
        string file = CraftedStoreFile(store);
        await _craftedStoreGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var items = ReadCraftedStore(file, out string? readError);
            if (items is null)
            {
                Audit.Write(user, null, "item:save", "failed", $"{detail}: {readError}");
                return new(false, L.Text("The saved items could not be read: {0}", readError ?? ""), Snapshot);
            }
            item.Saved = DateTime.UtcNow;
            var copy = item.Copy();
            copy.Key = item.Key;
            copy.Label = item.Label;
            int at = items.FindIndex(i => i.Key == copy.Key);
            if (at >= 0) items[at] = copy;
            else if (items.Count >= 500)
            {
                Audit.Write(user, null, "item:save", "failed", $"{detail}: saved-item library full");
                return new(false, L.Text("The saved-item library is full (500 items). Delete some saved items first."), Snapshot);
            }
            else items.Add(copy);
            try { WriteCraftedStore(file, items); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Audit.Write(user, null, "item:save", "failed", $"{detail}: {e.Message}");
                return new(false, L.Text("The saved items could not be written: {0}", e.Message), Snapshot);
            }
            Audit.Write(user, null, "item:save", "ok", detail);
            return new(true, L.Text("Saved {0}", summary), Snapshot);
        }
        finally { _craftedStoreGate.Release(); }
    }

    public Task<WebOperationResult?> DeleteCraftedItemAsync(bool unique, string? key, string? actor = null, CancellationToken cancellation = default) =>
        DeleteCraftedItemAsync(unique ? WebCraftedStore.Unique : WebCraftedStore.Item, key, actor, cancellation);

    /// <summary>Deletes one saved crafted item by its Key from the panel's data folder.</summary>
    public async Task<WebOperationResult?> DeleteCraftedItemAsync(WebCraftedStore store, string? key, string? actor = null, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 64) return new(false, L.Text("The saved item was not found."), Snapshot);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string file = CraftedStoreFile(store);
        await _craftedStoreGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var items = ReadCraftedStore(file, out string? readError);
            if (items is null)
            {
                Audit.Write(user, null, "item:delete", "failed", $"{key}: {readError}");
                return new(false, L.Text("The saved items could not be read: {0}", readError ?? ""), Snapshot);
            }
            var removed = items.FirstOrDefault(i => i.Key == key);
            if (removed is null) return new(false, L.Text("The saved item was not found."), Snapshot);
            items.Remove(removed);
            try { WriteCraftedStore(file, items); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Audit.Write(user, null, "item:delete", "failed", $"{key}: {e.Message}");
                return new(false, L.Text("The saved items could not be written: {0}", e.Message), Snapshot);
            }
            string summary = string.IsNullOrWhiteSpace(removed.Label)
                ? (store == WebCraftedStore.Unique ? removed.Unique ?? removed.Base : removed.Base)
                : removed.Label;
            Audit.Write(user, null, "item:delete", "ok", $"{summary} ({key})");
            return new(true, L.Text("Deleted saved item."), Snapshot);
        }
        finally { _craftedStoreGate.Release(); }
    }

    /// <summary>Whether a custom item catalog translation file was imported for this panel language.</summary>
    public bool HasCustomCrafterTranslations(string language) =>
        L.Supported(language) is { } tag && File.Exists(CrafterLanguage.LocalPath(tag, SettingsStore.DataDirectory));

    /// <summary>Validates a Waypoint item catalog translation file (.jsonl, up to 64 MB) and stores it for the given panel
    /// language in the panel's data folder (<c>data/localization/crafter.&lt;tag&gt;.jsonl</c>).</summary>
    public async Task<WebOperationResult?> ImportCrafterTranslationsAsync(Stream? source, string language, string? actor = null, CancellationToken cancellation = default)
    {
        if (source is null) return new(false, L.Text("No file was selected."), Snapshot);
        if (L.Supported(language) is not { } tag)
            return new(false, L.Text("Unsupported language for item translations."), Snapshot);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _crafterLanguageGate.WaitAsync(cancellation).ConfigureAwait(false);
        string folder = Path.Combine(SettingsStore.DataDirectory, "localization");
        string temp = Path.Combine(folder, $".import-{Guid.NewGuid():N}.jsonl");
        try
        {
            Directory.CreateDirectory(folder);
            await using (var file = File.Create(temp))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > 64L * 1024 * 1024)
                        return new(false, L.Text("The translation file exceeds Waypoint's 64 MB limit."), Snapshot);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                }
            }
            int count = CrafterLanguage.ImportFile(temp, tag, SettingsStore.DataDirectory);
            Audit.Write(user, null, "crafter:translations-import", "ok", $"{tag}: {count} entries");
            return new(true, L.Text("{0} item translation entries imported for {1}.", count, tag), Snapshot);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "crafter:translations-import", "cancelled", tag);
            return new(false, L.Text("Importing item translations was cancelled."), Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or FormatException or ArgumentException or KeyNotFoundException or InvalidOperationException or NotSupportedException)
        {
            Audit.Write(user, null, "crafter:translations-import", "failed", $"{tag}: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _crafterLanguageGate.Release();
        }
    }

    /// <summary>Removes the custom item catalog translation file for the language, restoring the bundled catalog.</summary>
    public async Task<WebOperationResult?> RemoveCrafterTranslationsAsync(string language, string? actor = null, CancellationToken cancellation = default)
    {
        if (L.Supported(language) is not { } tag)
            return new(false, L.Text("Unsupported language for item translations."), Snapshot);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _crafterLanguageGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string path = CrafterLanguage.LocalPath(tag, SettingsStore.DataDirectory);
            if (File.Exists(path)) File.Delete(path);
            Audit.Write(user, null, "crafter:translations-reset", "ok", tag);
            return new(true, L.Text("Custom item translations removed for {0}.", tag), Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            Audit.Write(user, null, "crafter:translations-reset", "failed", $"{tag}: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { _crafterLanguageGate.Release(); }
    }

    /// <summary>Samples CPU share, working set, threads and uptime for the processes in the last inspected snapshot.
    /// CPU percent is the share since the previous call (0 on the first sample; at most 100 across all cores).</summary>
    public Task<IReadOnlyList<WebServicePerformance>> SamplePerformanceAsync(CancellationToken cancellation = default)
    {
        var snapshot = Snapshot;
        if (snapshot is null) return Task.FromResult<IReadOnlyList<WebServicePerformance>>([]);
        return Task.Run<IReadOnlyList<WebServicePerformance>>(() =>
        {
            var rows = new List<WebServicePerformance>();
            lock (_perfLock)
            {
                var names = snapshot.Services.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string removed in _perfSamples.Keys.Where(k => !names.Contains(k)).ToArray()) _perfSamples.Remove(removed);
                long now = Stopwatch.GetTimestamp();
                foreach (var service in snapshot.Services)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (service.ProcessId == 0)
                    {
                        rows.Add(new(service.Name, 0, false, 0, 0, 0, TimeSpan.Zero, service.Ports));
                        continue;
                    }
                    try
                    {
                        using var process = Process.GetProcessById(service.ProcessId);
                        if (process.HasExited)
                        {
                            rows.Add(new(service.Name, 0, false, 0, 0, 0, TimeSpan.Zero, service.Ports));
                            continue;
                        }
                        TimeSpan cpu = process.TotalProcessorTime;
                        double percent = 0;
                        if (_perfSamples.TryGetValue(service.Name, out var previous) && previous.Pid == service.ProcessId)
                        {
                            TimeSpan wall = Stopwatch.GetElapsedTime(previous.At, now);
                            if (wall > TimeSpan.Zero)
                                percent = Math.Clamp((cpu - previous.Cpu).TotalSeconds / wall.TotalSeconds / Math.Max(1, Environment.ProcessorCount) * 100d, 0d, 100d);
                        }
                        _perfSamples[service.Name] = (service.ProcessId, cpu, now);
                        TimeSpan uptime = DateTime.Now - process.StartTime;
                        if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;
                        rows.Add(new(service.Name, service.ProcessId, true, percent, process.WorkingSet64 / 1048576d,
                            process.Threads.Count, uptime, service.Ports));
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        rows.Add(new(service.Name, 0, false, 0, 0, 0, TimeSpan.Zero, service.Ports));
                    }
                }
            }
            return rows;
        }, cancellation);
    }

    /// <summary>Gateway operation latency from the <c>LocalExile.Gateway</c> duration histogram, read through an EventPipe
    /// diagnostics session on the running Gateway process. Attaches automatically to the Gateway PID in the current service
    /// snapshot and restarts the session when that PID changes; history is kept for up to an hour. Safe to call every
    /// second; returns rows (busiest first) and time series for the five busiest operations' p95 and server time.</summary>
    public Task<WebServerTimings> ServerTimingsAsync(int windowSeconds = 60, string? kind = null, CancellationToken cancellation = default)
    {
        var gateway = Snapshot?.Services.FirstOrDefault(s => s.Name.Equals("Gateway", StringComparison.OrdinalIgnoreCase));
        int? gatewayPid = gateway is { ProcessId: > 0 } && ProcessAlive(gateway.ProcessId) ? gateway.ProcessId : null;
        GatewayTimingsSession? session;
        string? failure;
        lock (_timingsLock)
        {
            if (gatewayPid is int pid)
            {
                if (_timingsSession is not null && (_timingsSession.Pid != pid || _timingsSession.NeedsRetry))
                {
                    if (_timingsSession.Pid == pid)
                    {
                        _timingsFailure = _timingsSession.Error ?? _timingsSession.TimingsError ?? L.Text("the timings session ended");
                        _timingsFailurePid = pid;
                        _timingsRetryAfterUtc = DateTime.UtcNow.AddSeconds(15);
                    }
                    _timingsSession.Dispose();
                    _timingsSession = null;
                }
                if (_timingsSession is null && !(_timingsFailurePid == pid && _timingsFailure is not null && DateTime.UtcNow < _timingsRetryAfterUtc))
                {
                    var created = new GatewayTimingsSession(pid, _timings, () => _timingsClock.Elapsed.TotalSeconds);
                    if (created.NeedsRetry)
                    {
                        _timingsFailure = created.Error ?? created.TimingsError ?? L.Text("the timings session ended");
                        _timingsFailurePid = pid;
                        _timingsRetryAfterUtc = DateTime.UtcNow.AddSeconds(15);
                        created.Dispose();
                    }
                    else
                    {
                        _timingsSession = created;
                        _timingsFailure = null;
                        _timingsFailurePid = 0;
                    }
                }
                session = _timingsSession;
                failure = session?.Error ?? session?.TimingsError
                    ?? (_timingsFailurePid == pid && DateTime.UtcNow < _timingsRetryAfterUtc ? _timingsFailure : null);
            }
            else
            {
                _timingsSession?.Dispose();
                _timingsSession = null;
                _timingsFailure = null;
                _timingsFailurePid = 0;
                session = null;
                failure = null;
            }
        }
        double now = _timingsClock.Elapsed.TotalSeconds;
        int window = Math.Clamp(windowSeconds, 30, 3600);
        double from = now - window;
        string filter = kind ?? "";
        var rows = _timings.Window(from, now).Where(r => filter.Length == 0 || r.Kind == filter).ToList();
        var slow = new List<WebTimingSeries>();
        var load = new List<WebTimingSeries>();
        foreach (var row in rows.Take(5))
        {
            var (p95, loadSeries) = _timings.Series(row.Key);
            slow.Add(new WebTimingSeries(row.Label, MapTimingSeries(p95, from, window)));
            load.Add(new WebTimingSeries(row.Label, MapTimingSeries(loadSeries, from, window)));
        }
        string state = session is not null
            ? session.TimingsError is { } timingsError ? L.Text("no timings: {0}", timingsError) : L.Text("Gateway pid {0}", session.Pid)
            : gatewayPid is null ? L.Text("Gateway not running")
            : failure is { } error ? L.Text("no timings: {0}; retrying shortly", error)
            : L.Text("connecting to Gateway pid {0}…", gatewayPid.Value);
        return Task.FromResult(new WebServerTimings(rows, slow, load, state, window, session is not null,
            session?.Error ?? session?.TimingsError ?? failure));
    }

    static IReadOnlyList<WebTimingPoint> MapTimingSeries(TimingSeries series, double from, double window)
    {
        double denominator = Math.Max(1, window);
        return [.. series.Since(from - 1).Select(point => new WebTimingPoint(
            Math.Clamp((point.T - from) / denominator, 0d, 1d), double.IsNaN(point.V) ? null : point.V))];
    }

    static bool ProcessAlive(int pid) => GatewayStopSignal.IsAlive(pid);

    /// <summary>Whether the Path of Building importer's offline game data is present, plus the save accounts,
    /// characters and leagues available as import targets.</summary>
    public Task<WebPobStatus> PobStatusAsync(CancellationToken cancellation = default) => Task.Run(() =>
    {
        if (!HasLocalExile)
            return new WebPobStatus(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), [], []);
        if (!PobBuildImporter.IsDataAvailable(RepoPath, out string? missing))
            return new WebPobStatus(false, L.Text("Path of Building import data is unavailable: {0}", missing ?? ""), [], []);
        IReadOnlyList<PobAccountInfo> accounts = [];
        IReadOnlyList<string> leagues = [];
        try { accounts = PobSaveApplier.ListAccountsAndCharacters(RepoPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { }
        RememberPrivateNames(accounts);
        try { leagues = PobSaveApplier.ListLeagues(RepoPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { }
        if (leagues.Count == 0) leagues = ["Standard"];
        return new WebPobStatus(true, null, accounts, leagues);
    }, cancellation);

    /// <summary>Converts and validates a Path of Building share code, XML document or supported sharing URL without
    /// changing any save. Read-only and safe while servers run.</summary>
    public async Task<WebPobPreviewResult> PreviewPobAsync(string input, bool strict, CancellationToken cancellation = default)
    {
        if (!HasLocalExile)
            return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        if (!PobBuildImporter.IsDataAvailable(RepoPath, out string? missing))
            return new(false, L.Text("Path of Building import data is unavailable: {0}", missing ?? ""));
        string text = (input ?? "").Trim();
        if (text.Length == 0)
            return new(false, L.Text("Paste a Path of Building share code, XML or a supported sharing URL."));
        try
        {
            if (PobUrlFetcher.IsUrl(text))
            {
                if (!PobUrlFetcher.IsSupportedUrl(text))
                    return new(false, L.Text("Unsupported Path of Building sharing URL."));
                text = await PobUrlFetcher.FetchAsync(text, cancellation).ConfigureAwait(false);
            }
            var preview = await Task.Run(() => PobBuildImporter.Preview(text, RepoPath, strict, cancellation), cancellation).ConfigureAwait(false);
            return new(preview.Success,
                preview.Success ? L.Text("Build preview ready.") : (preview.Errors.FirstOrDefault() ?? L.Text("The build could not be converted.")),
                preview, preview.Success ? text : null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or ArgumentException or JsonException or TaskCanceledException or TimeoutException)
        {
            return new(false, e.Message);
        }
    }

    /// <summary>Backs up the saves and imports a previously previewed Path of Building build as a new character or over
    /// an existing one. Refused while the game or any LocalExile server runs; backing up first is mandatory. The caller
    /// must have passed a server-side confirmation token in the UI.</summary>
    public async Task<WebPobImportResult> ImportPobAsync(WebPobImportRequest request, string? actor = null, CancellationToken cancellation = default)
    {
        string input = (request.Input ?? "").Trim();
        if (input.Length == 0)
            return new(false, L.Text("Paste a Path of Building share code, XML or a supported sharing URL."));
        // A sharing URL is fetched once, during preview; the import must carry the exact content that was previewed
        // and confirmed, never re-download a URL that may have changed in between.
        if (PobUrlFetcher.IsUrl(input))
            return new(false, L.Text("Sharing URLs are downloaded during preview. Preview the build again, then import the previewed build."));
        if (!HasLocalExile)
            return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."));
        if (!PowerShellAvailable) return new(false, PowerShellMissingMessage);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Import Path of Building build";
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false)) return new(false, L.Text("Another operation is running."));
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            AppendOutput($"> {title}");
            var preview = await Task.Run(() => PobBuildImporter.Preview(input, RepoPath, request.Strict, abort.Token), abort.Token).ConfigureAwait(false);
            if (!preview.Success || preview.PreparedBuild is not { } prepared)
                return new(false, preview.Errors.FirstOrDefault() ?? L.Text("The build could not be converted."));

            var accounts = PobSaveApplier.ListAccountsAndCharacters(RepoPath);
            RememberPrivateNames(accounts);
            string requestedAccount = (request.AccountName ?? "").Trim();
            var account = accounts.FirstOrDefault(a => a.Name.Equals(requestedAccount, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(L.Text("Account '{0}' was not found. Create it on the Accounts page first.", requestedAccount));
            string characterName;
            string league;
            if (request.CreateCharacter)
            {
                if (!PobSaveApplier.IsValidCharacterName(request.CharacterName, out string? nameError))
                    return new(false, nameError ?? L.Text("Enter a valid character name (3-23 letters, digits, _ or -)."));
                characterName = request.CharacterName.Trim();
                if (accounts.Any(a => a.Characters.Any(c => c.Name.Equals(characterName, StringComparison.OrdinalIgnoreCase))))
                    return new(false, L.Text("A character named '{0}' already exists. Pick a different name or choose the existing character.", characterName));
                league = string.IsNullOrWhiteSpace(request.League) ? "Standard" : request.League.Trim();
            }
            else
            {
                string requestedCharacter = (request.CharacterName ?? "").Trim();
                var existing = account.Characters.FirstOrDefault(c => c.Name.Equals(requestedCharacter, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException(L.Text("Character '{0}' was not found on account '{1}'.", requestedCharacter, account.Name));
                if (existing.IsHardcoreDead)
                    return new(false, L.Text("Cannot import into a dead Hardcore character."));
                characterName = existing.Name;
                league = existing.League;
            }

            var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput($"{title}: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage);
            }
            var before = inspection.Snapshot;
            if (before.HasServers || before.GameRunning || DirectServersRunning || before.EditConflicts.Length > 0 || before.AccountWriteBlockedReason.Length > 0)
                return new(false, L.Text("Stop the game and all LocalExile servers before importing a build into a character."));

            bool backupOk = false;
            string? backupMessage = null;
            try
            {
                var backup = await _client.RunAsync(Settings, "Backup", log: AppendOutput, cancellation: abort.Token).ConfigureAwait(false);
                if (backup.Snapshot is not null) Snapshot = backup.Snapshot;
                backupOk = backup.Ok;
                if (!backup.Ok) backupMessage = backup.Message;
                else AppendOutput(L.Text("Saves backed up before import."));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                or JsonException or Microsoft.Data.Sqlite.SqliteException or TaskCanceledException or System.ComponentModel.Win32Exception)
            {
                backupMessage = e.Message;
            }
            if (!backupOk)
            {
                string fallbackDir = Path.Combine(RepoPath, "data", "backups", $"pob-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
                await Task.Run(() => PobSaveApplier.CreateSqliteBackup(RepoPath, fallbackDir), abort.Token).ConfigureAwait(false);
                AppendOutput($"Backup adapter unavailable ({(backupMessage ?? "unknown error")}); wrote a direct SQLite backup to {fallbackDir}.");
            }

            var recentInspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!recentInspection.Ok || recentInspection.Snapshot is null)
                return new(false, InspectFailedMessage);
            var recent = recentInspection.Snapshot;
            if (recent.HasServers || recent.GameRunning || DirectServersRunning || recent.EditConflicts.Length > 0 || recent.AccountWriteBlockedReason.Length > 0)
                return new(false, L.Text("The game or a LocalExile server started before the import could run. Stop them and try again."));

            var applied = await Task.Run(() => request.CreateCharacter
                ? PobSaveApplier.CreateAndApply(RepoPath, account.Name, characterName, league, prepared)
                : PobSaveApplier.Apply(RepoPath, account.Name, characterName, prepared), abort.Token).ConfigureAwait(false);
            _ = await InspectWithinGateAsync(CancellationToken.None).ConfigureAwait(false);

            string outcome = request.CreateCharacter
                ? L.Text("Imported as new character '{0}'", characterName)
                : L.Text("Imported into '{0}'", characterName);
            string message = L.Text("{0}: {1}. Backup saved.", outcome, prepared.Summary);
            if (applied.ImbuesLeftOut > 0)
            {
                message += " " + L.Text("{0} imbued support(s) were left out: start and stop LocalExile once, then import again.", applied.ImbuesLeftOut);
                AppendOutput($"[PoB] left out {applied.ImbuesLeftOut} imbued support(s): items.support_gem_index is missing.");
            }
            Audit.Write(user, null, "pob:import", "ok",
                $"{account.Name}/{characterName} as {(request.CreateCharacter ? "new" : "existing")} level {preview.Level} {preview.Class}, {preview.EquippedItemCount} items, {preview.SocketedGemCount} gems");
            AppendOutput($"{title}: done: {account.Name}/{characterName} ({preview.Level} {preview.Class})");
            return new(true, message, applied);
        }
        catch (OperationCanceledException)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "pob:import", "cancelled", title);
            return new(false, L.Text("Importing the build was cancelled."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or ArgumentException or JsonException or HttpRequestException or TaskCanceledException
            or System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, "pob:import", "failed", e.Message);
            return new(false, e.Message);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }

    public void Dispose()
    {
        lock (_timingsLock)
        {
            _timingsSession?.Dispose();
            _timingsSession = null;
        }
        DisposeClientBridge();
        _relay.Dispose();
        _modCompatibility.Dispose();
        Logs.Dispose();
        _gate.Dispose();
        _gatewayAskGate.Dispose();
        _autoBackupGate.Dispose();
        _lootFilterHttp?.Dispose();
        _lootFilterGate.Dispose();
        StopMapBackend();
        _mapViewerGate.Dispose();
    }
}
