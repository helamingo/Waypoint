using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core;

namespace Waypoint.Web;

public enum WebLiveMode { StartServers, StopAll }

public sealed record WebOperationResult(bool Ok, string Message, RuntimeSnapshot? Snapshot, bool Busy = false, bool Cancelled = false);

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
    string? SteamAccount);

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
    bool HasPatchedClient,
    string? ClientLayout,
    string? ClientBuild,
    string[] SupportedBuilds,
    string? PackProblem);

public sealed record PlayerPackResult(bool Ok, string Message, string? FilePath = null, string? FileName = null);

/// <summary>The web host's single owner of one LocalExile checkout. It uses only the same hooks the desktop Waypoint uses:
/// the adapter (RuntimeBridge.ps1) and the checkout's live.ps1 / release launcher.</summary>
public sealed class WebRuntime : IDisposable
{
    public WebOptions Options { get; }
    public WebLogHub Logs { get; }
    public PendingConfirmations Confirmations { get; } = new();
    public AuditLog Audit { get; }
    public string RepoPath => Options.RepoPath;
    public LauncherSettings Settings { get; }

    readonly RuntimeClient _client;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _outputLock = new();
    readonly StringBuilder _output = new();
    readonly WebSettingsStore _webSettings;
    readonly PatchRelay _relay = new();
    const int OutputLimit = 200_000;
    const int DefaultPatchRelayPort = 12996;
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
    /// <summary>A source checkout managed through live.ps1 and the adapter.</summary>
    public bool IsCheckout => WebOptions.IsCheckout(RepoPath);
    public bool HasLocalExile => IsRelease || IsCheckout;
    public string? BusyDetail
    {
        get { lock (_outputLock) return _busyDetail; }
    }
    public double? BusyPercent
    {
        get { lock (_outputLock) return _busyPercent; }
    }
    public bool CanCancel => Volatile.Read(ref _activeCancel) is not null;
    /// <summary>The newest Steam sign-in QR, row by row (true is a dark square), while waiting for sign-in.</summary>
    public bool[][]? SteamQr => Volatile.Read(ref _steamQr);
    public string? SteamAccount => _webSettings.SteamAccount;

    public event Action? Changed;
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
        Settings = new LauncherSettings(RepositoryPath: options.RepoPath, UseLocalProfile: true, AutomaticBackups: true,
            HotReload: true, Language: "en", CaptureAreaLayouts: false);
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

    async Task<bool> EnterAsync(string name)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return false;
        BusyWith = name;
        Changed?.Invoke();
        return true;
    }

    void Leave()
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
        string? fileHint = null, CancellationToken cancellation = default, string? actor = null)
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
            return await OperateAsync(action, title, mod: request, cancellation: cancellation, actor: actor).ConfigureAwait(false);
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
            new ModRequest(Id: id, Target: kind == "modules" ? "Modules" : "Leagues", ExpectedHash: expectedHash), cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> SaveModSettingsAsync(string id, JsonObject values, string expectedHash, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SaveModSettings", "Save mod settings", values,
            new ModRequest(Id: id, ExpectedHash: expectedHash), fileHint: id + ".json", cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> SaveLeagueModulesAsync(JsonObject request, string expectedHash, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SaveLeagueModules", "Save league choices", request, new ModRequest(ExpectedHash: expectedHash), cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> CreateLeagueAsync(JsonObject request, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("CreateLeague", "Create league", request, cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> SetLeagueVisibilityAsync(JsonObject request, CancellationToken cancellation = default, string? actor = null) =>
        StageAndRun("SetLeagueVisibility", "Save league visibility", request, cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> ToggleModAsync(string id, bool enabled, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync(enabled ? "EnableMod" : "DisableMod", enabled ? "Enable mod" : "Disable mod", new ModRequest(Id: id), cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> BuildModAsync(string id, string project, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("BuildMod", "Build mod", new ModRequest(Id: id, Project: project), cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> BuildAllModsAsync(CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("BuildMods", "Build all mods", cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> ReloadModAsync(string id, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("ReloadMod", "Reload mod", new ModRequest(Id: id), cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> BackupAsync(CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("Backup", "Back up now", cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> RestoreBackupAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("RestoreBackup", "Restore saves", backupId: backupId, cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> DeleteBackupAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("DeleteBackup", "Delete backup", backupId: backupId, cancellation: cancellation, actor: actor);

    public Task<WebOperationResult?> RestoreModChoicesAsync(string backupId, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("RestoreModChoices", "Restore mod choices", backupId: backupId, cancellation: cancellation, actor: actor);

    public async Task<(AccountInventory? Inventory, string? Error)> QueryAccountsAsync(CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return (null, "LocalExile is not installed yet. Open Install & setup to download a release.");
        if (!await EnterAsync("Read accounts").ConfigureAwait(false)) return (null, "Another operation is running.");
        try
        {
            var result = await _client.RunAsync(Settings, "QueryAccounts", cancellation: cancellation).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            return (result.AccountData, result.Ok ? null : result.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, e.Message);
        }
        finally { Leave(); }
    }

    public Task<WebOperationResult?> ManageAccountAsync(AccountDataRequest request, CancellationToken cancellation = default, string? actor = null) =>
        OperateAsync("ManageAccount", "Change account", accountData: request, cancellation: cancellation, actor: actor);

    public async Task<WebOperationResult?> RegisterAccountAsync(AccountRequest request, CancellationToken cancellation = default, string? actor = null)
    {
        if (!HasLocalExile) return new(false, "LocalExile is not installed yet. Open Install & setup to download a release.", Snapshot);
        if (LocalExileReleases.IsInstall(RepoPath))
            return await OperateAsync("Register", "Create account", account: request, cancellation: cancellation, actor: actor).ConfigureAwait(false);
        return await RegisterViaDevHostAsync(request, cancellation, actor).ConfigureAwait(false);
    }

    async Task<WebOperationResult?> RegisterViaDevHostAsync(AccountRequest request, CancellationToken cancellation, string? actor)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync("Create account").ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        Process? startedHost = null;
        try
        {
            AppendOutput("> Create account");
            startedHost = await EnsureDevHostAsync(cancellation).ConfigureAwait(false);
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 7000, cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
            await using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            var payload = new JsonObject { ["op"] = "register", ["name"] = request.Name, ["password"] = request.Password };
            await writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
            string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15), cancellation).ConfigureAwait(false);
            if (line is null) throw new InvalidOperationException("The account service closed the connection.");
            var reply = JsonNode.Parse(line) as JsonObject;
            if (reply?["ok"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(reply?["error"]?.ToString() ?? "The account could not be created.");
            Audit.Write(user, null, "Register", "ok", "Create account");
            AppendOutput("Create account: done");
            return new(true, "Local account created. Sign in inside the game, then create a character there.", Snapshot);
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
                try
                {
                    if (!startedHost.HasExited) startedHost.Kill(entireProcessTree: true);
                    await startedHost.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException) { }
            }
            Leave();
        }
    }

    async Task<Process?> EnsureDevHostAsync(CancellationToken cancellation)
    {
        static bool Listening() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == 7000);
        if (Listening()) return null;
        AppendOutput("Building the account service…");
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
        using (var process = Process.Start(build) ?? throw new InvalidOperationException("Could not start dotnet."))
        {
            string stdout = await process.StandardOutput.ReadToEndAsync(cancellation).ConfigureAwait(false);
            string stderr = await process.StandardError.ReadToEndAsync(cancellation).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Build failed: GameServer.Host\n{(stdout + stderr).Trim()}");
        }
        string logs = Path.Combine(RepoPath, "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, "launcher-host.log");
        string err = Path.Combine(logs, "launcher-host.err");
        string hostDll = Path.Combine("src", "GameServer.Host", "bin", "Debug", "net10.0", "GameServer.Host.dll");
        Process? host;
        if (OperatingSystem.IsWindows())
        {
            host = Process.Start(new ProcessStartInfo("cmd.exe", $"/c dotnet \"{hostDll}\" 1>\"{log}\" 2>\"{err}\"")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = RepoPath,
            });
        }
        else
        {
            host = Process.Start(new ProcessStartInfo("setsid", ["sh", "-c", "log=$1; err=$2; shift 2; exec \"$@\" </dev/null >\"$log\" 2>\"$err\"", "sh", log, err, "dotnet", hostDll])
            {
                UseShellExecute = false,
                WorkingDirectory = RepoPath,
            });
        }
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!Listening())
            {
                if (DateTime.UtcNow > deadline)
                    throw new InvalidOperationException($"The account service did not start: {(File.Exists(err) ? File.ReadAllText(err).Trim() : "")}");
                await Task.Delay(250, cancellation).ConfigureAwait(false);
            }
            AppendOutput("Account service is listening on 127.0.0.1:7000");
            return host;
        }
        catch
        {
            try { if (host is { HasExited: false }) host.Kill(entireProcessTree: true); } catch { }
            host?.Dispose();
            throw;
        }
    }

    public async Task<WebOperationResult?> RefreshAsync(CancellationToken cancellation = default)
    {
        if (!HasLocalExile)
        {
            Snapshot = null;
            InspectError = "LocalExile is not installed in this folder yet. Open Install & setup to download a release.";
            return new(false, InspectError, null);
        }
        if (!await EnterAsync("Inspect").ConfigureAwait(false)) return null;
        try
        {
            var result = await _client.RunAsync(Settings, "Inspect", cancellation: cancellation).ConfigureAwait(false);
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

    public async Task<WebOperationResult?> OperateAsync(string action, string title, ModRequest? mod = null, string? backupId = null,
        AccountRequest? account = null, AccountDataRequest? accountData = null, CancellationToken cancellation = default, string? actor = null)
    {
        if (!HasLocalExile) return new(false, "LocalExile is not installed yet. Open Install & setup to download a release.", Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        try
        {
            AppendOutput($"> {title}");
            var result = await _client.RunAsync(Settings, action, log: AppendOutput, cancellation: cancellation,
                progress: p => { if (!string.IsNullOrWhiteSpace(p.Detail)) AppendOutput($"[{p.Stage}] {p.Detail}"); },
                account: account, backupId: backupId, mod: mod, accountData: accountData).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            LastFailure = result.Ok || result.Cancelled ? null : result.Message;
            Audit.Write(user, null, action, result.Ok ? "ok" : result.Cancelled ? "cancelled" : "failed", title);
            AppendOutput(result.Ok ? $"{title}: done" : result.Cancelled ? $"{title}: cancelled" : $"{title}: {result.Message}");
            return new(result.Ok, result.Message, result.Snapshot, Cancelled: result.Cancelled);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
            or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastFailure = e.Message;
            Audit.Write(user, null, action, "failed", title);
            AppendOutput($"{title}: failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }

    /// <summary>Checks the folder is a source checkout or release and starts/stops the servers the same way the launcher does.</summary>
    public async Task<int?> RunLiveAsync(WebLiveMode mode, bool noBuild = false, bool noExtract = false, CancellationToken cancellation = default, string? actor = null)
    {
        if (!HasLocalExile)
        {
            Logs.Write("LocalExile is not installed yet. Open Install & setup to download a release.", Severity.Warning);
            return -1;
        }
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return null;
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string name = mode == WebLiveMode.StartServers ? "Start servers" : "Stop all";
        if (!await EnterAsync(name).ConfigureAwait(false)) return null;
        try
        {
            Logs.Write($"> live.ps1 {(mode == WebLiveMode.StartServers ? "-NoClient" : "-Stop")}");
            int code;
            if (LocalExileReleases.IsInstall(RepoPath))
                code = await RunInstallAsync(mode, cancellation).ConfigureAwait(false);
            else
                code = await RunSourceLiveAsync(mode, noBuild, noExtract, cancellation).ConfigureAwait(false);
            Audit.Write(user, null, mode == WebLiveMode.StartServers ? "server:start" : "server:stop", code == 0 ? "ok" : "failed", $"exit {code}");
            Logs.Write($"live.ps1 exited with {code}", code == 0 ? Severity.Info : Severity.Error);
            return code;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Audit.Write(user, null, mode == WebLiveMode.StartServers ? "server:start" : "server:stop", "failed", e.Message);
            Logs.Write($"{name} failed: {e.Message}", Severity.Error);
            return -1;
        }
        finally
        {
            try
            {
                var result = await _client.RunAsync(Settings, "Inspect").ConfigureAwait(false);
                if (result.Snapshot is not null) Snapshot = result.Snapshot;
                InspectError = result.Ok ? null : result.Message;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception) { }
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
        var args = new List<string> { "-NoClient" };
        if (mode == WebLiveMode.StopAll)
        {
            args = ["-Stop"];
        }
        else
        {
            if (noBuild) args.Add("-NoBuild");
            if (noExtract) args.Add("-NoExtract");
            if (!Settings.HotReload && text.Contains("[switch]$NoHotReload", StringComparison.Ordinal)) args.Add("-NoHotReload");
        }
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
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        await Task.WhenAny(ready.Task, exited.Task).ConfigureAwait(false);
        await Task.WhenAny(stdoutDone.Task, Task.Delay(750)).ConfigureAwait(false);
        if (process.HasExited) return process.ExitCode;
        return ready.Task.IsCompletedSuccessfully ? 0 : -1;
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
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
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
        int kept = ClientVersions.Kept(RepoPath).Count;
        bool steam = release && DepotTool.Supported && layout == ClientLayout.None && kept == 0;
        return new WebInstallStatus(RepoPath, release, checkout, version, commit,
            release && LocalExileReleases.IsSetUp(RepoPath), hasSaves, hasClient, clientDirExists, clientBuild, detected,
            described?.Bytes ?? 0, clientIsLink, layout.ToString(), supported, ClientCopy.FreeSpace(RepoPath), steam, SteamAccount);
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
        if (ReleaseVersion.Parse(tag) is null) return new(false, "That is not a LocalExile release tag.", Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = $"Install LocalExile {tag}";
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (IsCheckout)
                return new(false, "This folder is a source checkout. Release installation needs an empty folder or a release install.", Snapshot);
            if (IsRelease)
            {
                SetProgress("Checking running services…");
                var before = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
                if (before is { HasServers: true } or { GameRunning: true } || _installProcess is { HasExited: false })
                    return new(false, "Stop the game and all LocalExile servers before updating LocalExile.", before);
            }
            AppendOutput($"> {title}");
            SetProgress("Checking the release…");
            using var http = CreateHttpClient();
            var release = await LocalExileReleases.ByTagAsync(http, tag, abort.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"LocalExile release {tag} was not found.");
            var installed = IsRelease ? LocalExileReleases.Installed(RepoPath) : null;
            if (installed is not null && !release.Version.IsNewerThan(installed))
                return new(false, $"LocalExile {installed} is already the same or a newer version.", Snapshot);
            if (installed is not null && LocalExileReleases.HasSaves(RepoPath))
            {
                SetProgress("Backing up saves before updating…");
                string? backup = LocalExileReleases.BackUpSaves(RepoPath, installed, DateTime.Now);
                if (backup is not null) AppendOutput($"Saves backed up to {backup}");
            }
            bool extracting = false;
            long lastLogAt = 0;
            int lastPercent = -1;
            await LocalExileReleases.InstallAsync(http, release, RepoPath,
                (done, total) =>
                {
                    string label = extracting ? "Extracting" : "Downloading";
                    string text = total > 0
                        ? $"{label} LocalExile: {done / 1e6:0.#} of {total / 1e6:0.#} MB"
                        : $"{label} LocalExile…";
                    SetProgress(text, total > 0 ? (double)done / total : null);
                    int percent = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                    long now = Environment.TickCount64;
                    if (percent != lastPercent && now - lastLogAt >= 1500)
                    {
                        lastLogAt = now;
                        lastPercent = percent;
                        AppendOutput($"{label}: {done / 1e6:0.#} / {total / 1e6:0.#} MB");
                    }
                }, () =>
                {
                    extracting = true;
                    SetProgress("Extracting LocalExile…");
                    AppendOutput("Extracted; installing files…");
                }, abort.Token).ConfigureAwait(false);
            AppendOutput($"LocalExile {release.Version} installed.");
            Audit.Write(user, null, "release:install", "ok", title);
            var after = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            return new(true, $"LocalExile {release.Version} installed.", after);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "release:install", "cancelled", title);
            return new(false, "Installation cancelled. A running install was not changed.", Snapshot, Cancelled: true);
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
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Run LocalExile setup";
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (!IsRelease)
                return new(false, "Setup here is for a LocalExile release install. Install a release first.", Snapshot);
            SetProgress("Checking running services…");
            var before = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (before is { HasServers: true } or { GameRunning: true } || _installProcess is { HasExited: false })
                return new(false, "Stop the game and all LocalExile servers before running setup.", before);
            var args = new List<string> { "setup", "--no-update-check" };
            string clientDir = Path.Combine(RepoPath, "Client");
            if (Directory.Exists(clientDir) && !Directory.EnumerateFileSystemEntries(clientDir).Any())
                Directory.Delete(clientDir);
            bool hasClientDir = Directory.Exists(clientDir);
            string? clientSource = string.IsNullOrWhiteSpace(request.ClientFolder) ? null : Path.GetFullPath(request.ClientFolder.Trim());
            if (!hasClientDir)
            {
                if (clientSource is null)
                    return new(false, "No game client is in this folder yet. Download one from Steam or choose a client folder on this server first.", Snapshot);
                if (!Directory.Exists(clientSource))
                    return new(false, $"The client folder does not exist: {clientSource}", Snapshot);
                if (string.Equals(Path.TrimEndingDirectorySeparator(clientSource), Path.TrimEndingDirectorySeparator(RepoPath), StringComparison.OrdinalIgnoreCase))
                    return new(false, "Choose the Path of Exile client folder, not the LocalExile folder.", Snapshot);
                if (ClientLocator.Describe(clientSource) is not { Usable: true })
                    return new(false, $"That folder is not a Path of Exile {string.Join(" / ", ClientLocator.Current)} client that LocalExile can use. It needs a standalone Content.ggpk or a Steam Bundles2 folder.", Snapshot);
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
                return new(false, "This install has no account yet. Enter an account name, a password and repeat the password.", Snapshot);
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
                    "--client" => "LocalExile needs a game client folder before setup can go on.",
                    "--account" or "--password-stdin" => "LocalExile needs an account name and password before setup can go on.",
                    _ => $"LocalExile needs another option ({option}) that this panel does not provide.",
                };
                AppendOutput($"{title}: {needed}");
                Audit.Write(user, null, "release:setup", "failed", title);
                return new(false, needed, Snapshot);
            }
            if (result.Code != 0)
            {
                string error = result.Error ?? $"LocalExile setup exited with code {result.Code}.";
                AppendOutput($"{title}: failed: {error}");
                Audit.Write(user, null, "release:setup", "failed", title);
                return new(false, error, Snapshot);
            }
            AppendOutput("LocalExile setup finished.");
            Audit.Write(user, null, "release:setup", "ok", title);
            var after = await InspectWithinGateAsync(CancellationToken.None).ConfigureAwait(false);
            return new(true, "LocalExile is set up. Start the servers from Overview & control.", after);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "release:setup", "cancelled", title);
            return new(false, "Setup stopped. Completed steps are kept; run setup again to continue.", Snapshot, Cancelled: true);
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
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Remove game client";
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        try
        {
            if (!IsRelease)
                return new(false, "Removing the game client here is for a LocalExile release install.", Snapshot);
            SetProgress("Checking running services…");
            var before = await InspectWithinGateAsync(cancellation).ConfigureAwait(false);
            if (before is { HasServers: true } or { GameRunning: true } || _installProcess is { HasExited: false })
                return new(false, "Stop the game and all LocalExile servers before removing the game client.", before);
            AppendOutput($"> {title}");
            SetProgress("Removing the game client folder…");
            ClientLocator.RemoveClient(RepoPath);
            AppendOutput("Game client removed; its saved settings are kept for the next client.");
            Audit.Write(user, null, "client:remove", "ok", title);
            var after = await InspectWithinGateAsync(CancellationToken.None).ConfigureAwait(false);
            return new(true, "Game client removed. Choose a client and run Prepare LocalExile again.", after);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Audit.Write(user, null, "client:remove", "cancelled", title);
            return new(false, "Removing the game client was cancelled.", Snapshot, Cancelled: true);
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

    /// <summary>
    /// Downloads the newest client build this release's LocalExile runs from Steam, using the embedded (or fetched and
    /// SHA-256 checked) official DepotDownloader. Sign-in is DepotDownloader's own QR code shown on the Install page
    /// (no Steam password reaches Waypoint); only the account name is kept, and DepotDownloader keeps its token itself.
    /// Already downloaded files are resumed; a stop keeps what was fetched.
    /// </summary>
    public async Task<WebOperationResult?> DownloadSteamClientAsync(CancellationToken cancellation = default, string? actor = null)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = "Download game client from Steam";
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            if (!IsRelease)
                return new(false, "The Steam client download is available for a LocalExile release install.", Snapshot);
            SetProgress("Checking running services…");
            var before = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (before is { HasServers: true } or { GameRunning: true } || _installProcess is { HasExited: false })
                return new(false, "Stop the game and all LocalExile servers before downloading a game client.", before);
            if (ClientVersions.Layout(RepoPath) != ClientLayout.None)
                return new(false, "This folder already has a game client.", Snapshot);
            if (ClientVersions.Kept(RepoPath).Count != 0)
                return new(false, "This folder already keeps a game client. Use that copy before downloading another.", Snapshot);
            if (!DepotTool.Supported)
                return new(false, "The Steam download works on 64-bit Windows and Linux only.", Snapshot);
            AppendOutput($"> {title}");
            long lastToolAt = 0;
            SetProgress("Preparing the Steam download tool…");
            AppendOutput("Preparing DepotDownloader…");
            await DepotTool.InstallAsync(Options.DataDirectory, CreateHttpClient, (done, total) =>
            {
                SetProgress(total > 0 ? $"Preparing DepotDownloader: {done / 1e6:0.#} of {total / 1e6:0.#} MB" : "Preparing DepotDownloader…",
                    total > 0 ? (double)done / total : null);
                long now = Environment.TickCount64;
                if (now - lastToolAt > 1000) { lastToolAt = now; AppendOutput("Preparing DepotDownloader…"); }
            }, abort.Token).ConfigureAwait(false);
            string tool = DepotTool.Executable(Options.DataDirectory);
            string scratch = Path.Combine(DepotTool.Folder(Options.DataDirectory), "signin");
            SetProgress("Looking for the client build LocalExile runs…");
            var build = await Task.Run(() => ClientVersions.FirstDownload(RepoPath), abort.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("LocalExile did not list a Steam client build to download. Update LocalExile or use a client folder on this server.");
            async Task<string> SignInAsync()
            {
                Volatile.Write(ref _steamQr, null);
                AppendOutput("Waiting for Steam sign-in: scan the QR code with the Steam mobile app.");
                SetProgress("Waiting for Steam sign-in — scan the QR code with the Steam mobile app.", null, force: true);
                try
                {
                    string? signed = await SteamDownload.SignInAsync(tool, build, scratch, code =>
                    {
                        Volatile.Write(ref _steamQr, code);
                        Changed?.Invoke();
                    }, AppendOutput, abort.Token).ConfigureAwait(false);
                    if (signed is null || !SteamDownload.IsAccountName(signed))
                        throw new InvalidOperationException("Steam sign-in was not completed. Press Download from Steam to try again.");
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
            SetProgress("Checking the download size…");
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
            long needed = size + ClientVersions.Margin;
            if (ClientCopy.FreeSpace(RepoPath) is { } free && free < needed)
                throw new InvalidOperationException($"Not enough free space: Path of Exile {build.Version} needs {needed / 1e9:0.#} GB and {free / 1e9:0.#} GB are free.");
            AppendOutput($"Downloading Path of Exile {build.Version} ({build.Name}) from Steam into the folder's Client directory…");
            var result = await ClientVersions.SwitchAsync(RepoPath, build, SwitchWay.KeepBoth, tool, account,
                progress =>
                {
                    double? fraction = progress.Stage == "validate" ? null : progress.Fraction;
                    string detail = progress.Stage == "validate"
                        ? $"Verifying: {progress.Detail}"
                        : $"Downloading from Steam: {progress.Detail}";
                    SetProgress(detail, fraction);
                }, AppendOutput, abort.Token).ConfigureAwait(false);
            if (result.Outcome == SteamOutcome.Stopped || abort.IsCancellationRequested)
                throw new OperationCanceledException(abort.Token);
            if (result.Outcome == SteamOutcome.SignInNeeded)
            {
                _webSettings.SteamAccount = null;
                throw new InvalidOperationException("Steam asks for the sign-in again. Press Download from Steam to sign in.");
            }
            if (result.Outcome != SteamOutcome.Done)
                throw new InvalidOperationException(SteamDownload.Explain(result));
            AppendOutput($"Path of Exile {build.Version} downloaded from Steam.");
            Audit.Write(user, null, "client:steam", "ok", title);
            return new(true, $"Path of Exile {build.Version} downloaded. Run Prepare LocalExile next.", Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            AppendOutput($"{title}: cancelled");
            Audit.Write(user, null, "client:steam", "cancelled", title);
            return new(false, "Download stopped. Fetched files are kept and the download continues from them on the next try.", Snapshot, Cancelled: true);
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
        bool hasPatchedClient = File.Exists(Path.Combine(clientDir, "Game.patched.exe"));
        var layout = ClientVersions.Layout(RepoPath);
        string? layoutText = layout switch
        {
            ClientLayout.Standalone => "Standalone",
            ClientLayout.Steam => "Steam",
            ClientLayout.Link => "Link",
            _ => null
        };
        string? clientBuild = hasPatchedClient && layout is ClientLayout.Standalone or ClientLayout.Steam ? ClientLocator.BuildOf(clientDir) : null;
        string[] supported = HasLocalExile ? (LocalExileBuilds.Of(RepoPath) ?? []).Select(b => b.Version).Distinct(StringComparer.Ordinal).ToArray() : [];
        string? packProblem = !HasLocalExile
            ? "LocalExile is not installed."
            : !hasPatchedClient
                ? "Prepare LocalExile first: Client/Game.patched.exe is missing."
                : layout is not (ClientLayout.Standalone or ClientLayout.Steam)
                    ? "Client/ prefers a standalone or Steam Path of Exile client to make a player pack."
                    : null;
        return new(remote, playerHost, gatewayHost, config.LoginPort, config.GatewayPort, config.PatchPort, relayPort,
            config.LoginBindAddress, config.GatewayBindAddress, LocalExileConfig.PathFor(RepoPath), locals,
            _relay.Running, _relay.ListenPort, _relay.TargetPort, _relay.Error, IsRelease, IsCheckout, hasPatchedClient,
            layoutText, clientBuild, supported, packProblem);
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
        string playerHost = (request.PlayerHost ?? "").Trim();
        string gatewayHost = (request.GatewayHost ?? "").Trim();
        if (!LocalExileConfig.IsValidHost(playerHost))
            return new(false, "Player address must be an IPv4 address or a hostname (letters, digits, dots and hyphens, no port).", Snapshot);
        if (!LocalExileConfig.IsValidHost(gatewayHost))
            return new(false, "Gateway public address must be an IPv4 address or a hostname (no port).", Snapshot);
        if (!LocalExileConfig.IsValidPort(request.LoginPort) || !LocalExileConfig.IsValidPort(request.GatewayPort)
            || !LocalExileConfig.IsValidPort(request.PatchPort) || !LocalExileConfig.IsValidPort(request.PatchRelayPort))
            return new(false, "All ports must be between 1 and 65535.", Snapshot);
        int[] ports = [request.LoginPort, request.GatewayPort, request.PatchPort, request.PatchRelayPort];
        if (ports.Distinct().Count() != ports.Length)
            return new(false, "Login, Gateway, Patch and Patch relay ports must all be different.", Snapshot);
        if (request.RemotePlayers && request.PatchPort == request.PatchRelayPort)
            return new(false, "The Patch relay port must differ from the Patch port.", Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.", Snapshot, Busy: true);
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.", Snapshot, Busy: true);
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
                return new(false, $"Settings were saved, but the Patch relay is not running: {relayError}", Snapshot);
            }
            Audit.Write(user, null, "network:save", "ok", detail);
            return new(true, "Network settings saved. Restart LocalExile servers to apply address or port changes.", Snapshot);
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
        if (checkoutLock is null) return new(false, "Another Waypoint instance is using this checkout.");
        if (!await EnterAsync(title).ConfigureAwait(false)) return new(false, "Another operation is running.");
        string? temporary = null;
        bool completed = false;
        try
        {
            var state = BuildNetworkState();
            if (state.PackProblem is { Length: > 0 } problem) return new(false, problem);
            if (!state.RemotePlayers) return new(false, "Enable remote players and save the network settings first.");
            if (!state.RelayRunning) return new(false, state.RelayError is { Length: > 0 } error
                ? $"The Patch relay is not running: {error}"
                : "The Patch relay is not running. Save the network settings with a free Patch relay port first.");
            if (state.ClientLayout is not ("Standalone" or "Steam")) return new(false, "The client layout must be standalone or Steam.");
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
            string readme = BuildPlayerPackReadme(state);
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                await AddFileAsync(archive, "Game.patched.exe", Path.Combine(RepoPath, "Client", "Game.patched.exe"), cancellation).ConfigureAwait(false);
                AddBytes(archive, "gateway_list.txt", gateway);
                if (state.ClientLayout == "Steam") AddBytes(archive, "Bundles2/gateway_list.txt", gateway);
                AddBytes(archive, "README.txt", Encoding.UTF8.GetBytes(readme));
            }
            string fileName = $"localexile-player-pack-{SanitizeFileName(state.ClientLayout)}.zip";
            AppendOutput($"Player pack built ({new FileInfo(temporary).Length / 1e6:0.#} MB).");
            Audit.Write(user, null, "players:pack", "ok", $"Player pack for {state.PlayerHost}:{state.LoginPort}, {state.ClientLayout}");
            completed = true;
            return new(true, "Player pack ready.", temporary, fileName);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "players:pack", "cancelled", title);
            return new(false, "Building the player pack was cancelled.");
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

    async Task<RuntimeSnapshot?> InspectWithinGateAsync(CancellationToken cancel)
    {
        if (!HasLocalExile) { Snapshot = null; return null; }
        try
        {
            var result = await _client.RunAsync(Settings, "Inspect", cancellation: cancel).ConfigureAwait(false);
            if (result.Snapshot is not null) Snapshot = result.Snapshot;
            InspectError = result.Ok ? null : result.Message;
            return result.Snapshot;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            InspectError = e.Message;
            return Snapshot;
        }
    }

    public void Dispose()
    {
        _relay.Dispose();
        Logs.Dispose();
        _gate.Dispose();
    }
}
