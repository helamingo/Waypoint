using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core;

namespace Waypoint.Web;

public enum WebLiveMode { StartServers, StopAll }

public sealed record WebOperationResult(bool Ok, string Message, RuntimeSnapshot? Snapshot, bool Busy = false, bool Cancelled = false);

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
    const int OutputLimit = 200_000;
    Process? _installProcess;

    public RuntimeSnapshot? Snapshot { get; private set; }
    public string? InspectError { get; private set; }
    public string? LastFailure { get; private set; }
    public string? BusyWith { get; private set; }
    public bool IsBusy => _gate.CurrentCount == 0;

    public event Action? Changed;
    public event Action<string>? Output;

    public WebRuntime(WebOptions options, AuditLog audit)
    {
        Options = options;
        Audit = audit;
        Directory.CreateDirectory(options.DataDirectory);
        SettingsStore.DataDirectory = Path.Combine(options.DataDirectory, "data");
        SettingsStore.BackupsDirectory = Path.Combine(options.DataDirectory, "backups");
        Directory.CreateDirectory(SettingsStore.DataDirectory);
        Directory.CreateDirectory(SettingsStore.BackupsDirectory);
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
        _gate.Release();
        Changed?.Invoke();
    }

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

    public void Dispose()
    {
        Logs.Dispose();
        _gate.Dispose();
    }
}
