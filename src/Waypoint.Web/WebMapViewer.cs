using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebMapAreaDocument(string? Id, string? Name, int AreaLevel = 0, int[]? TopologiesKeys = null);

public sealed record WebMapArea(string Id, string Name, int? AreaLevel = null)
{
    public string Display => $"{Name}  ({Id})";
}

public sealed record WebMapStatus(bool Available, string? Reason, IReadOnlyList<WebMapArea> Areas);
public sealed record WebMapResult(WebMapData? Map, string? Error, bool Cancelled = false);
public sealed record WebMapBoss(string Id, string Name);
public sealed record WebMapTile(int X, int Y, string Path, int Orientation = 0, int Height = 0, int Ox = 0, int Oy = 0);
public sealed record WebMapCatalog(string Path, int Count = 0);
public sealed record WebMapExit(int X, int Y, string Kind, int Number = 0, string? Destination = null, string? Label = null,
    string? DestinationId = null, int? TargetX = null, int? TargetY = null, bool Enabled = true);
public sealed record WebMapEntrance(int X, int Y, int Number = 0, string? Destination = null, string? DestinationId = null, bool Enabled = true);
public sealed record WebMapObject(int X, int Y, string Type, string? Model = null);
public sealed record WebMapPoint(int X, int Y, string Name, string? Room = null, IReadOnlyList<WebMapBoss>? Bosses = null,
    bool BossesAreCandidates = false);

/// <summary>Layer switches shared with the browser canvas; persisted in the panel's web-settings.json.</summary>
public sealed record WebMapLayers(
    bool Walkability = true,
    bool Grid = false,
    bool Markers = true,
    bool TeleportLinks = false,
    bool MonsterPacks = false,
    bool Encounters = false,
    bool InternalMarkers = false,
    bool AllTiles = false);

public sealed record WebMapData(
    string Area = "", string Id = "", int Width = 0, int Height = 0, int WalkWidth = 0, int WalkHeight = 0, byte[]? Walk = null,
    IReadOnlyList<WebMapTile>? Tiles = null, IReadOnlyList<WebMapCatalog>? Catalog = null, IReadOnlyList<WebMapExit>? Exits = null,
    IReadOnlyList<WebMapEntrance>? Entrances = null, IReadOnlyList<WebMapObject>? Objects = null,
    IReadOnlyList<WebMapPoint>? Points = null, uint? Seed = null, uint? RequestedSeed = null, int? Level = null,
    IReadOnlyList<MapPackAnchor>? PackAnchors = null, IReadOnlyList<MapSpawnPack>? MonsterPacks = null,
    IReadOnlyList<MapEncounterAnchor>? Encounters = null, IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? PackWarnings = null, string? CheckoutCommit = null, bool? HasTrackedChanges = null);

public sealed partial class WebRuntime
{
    static readonly JsonSerializerOptions MapJson = new() { PropertyNameCaseInsensitive = true };
    readonly SemaphoreSlim _mapViewerGate = new(1, 1);
    MapViewerHelper? _mapHelper;
    Process? _mapProcess;
    HttpClient? _mapHttp;
    string? _mapBaseUrl;
    readonly StringBuilder _mapHelperOutput = new();

    /// <summary>Test hook returning a fake helper address and client instead of building and starting the helper.</summary>
    internal Func<CancellationToken, Task<(string BaseUrl, HttpClient Http)>>? MapBackendOverride { get; set; }

    public Task<WebMapStatus> MapStatusAsync(CancellationToken cancellation = default) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        if (!MapViewerHelper.IsAvailable(RepoPath))
            return new WebMapStatus(false, L.Text("The map viewer needs a source checkout with the terrain generator and extracted game data (data/game-files.zip and data/tables/WorldAreas.json)."), []);
        try
        {
            string path = Path.Combine(RepoPath, "data", "tables", "WorldAreas.json");
            using var stream = File.OpenRead(path);
            var files = JsonSerializer.Deserialize<List<WebMapAreaDocument>>(stream, MapJson) ?? [];
            var areas = files.Where(a => !string.IsNullOrWhiteSpace(a.Id) && a.TopologiesKeys is { Length: > 0 })
                .Select(a => new WebMapArea(a.Id!, string.IsNullOrWhiteSpace(a.Name) ? a.Id! : a.Name!, a.AreaLevel > 0 ? a.AreaLevel : null))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
            return new WebMapStatus(true, null, areas);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return new WebMapStatus(false, e.Message, []);
        }
    }, cancellation);

    public async Task<WebMapResult> GenerateMapAsync(string? areaId, uint seed, int? level = null, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(areaId)) return new(null, L.Text("Select an area."));
        if (level is < 1 or > 100) return new(null, L.Text("Enter a valid seed and area level."));
        try { await _mapViewerGate.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return new(null, null, Cancelled: true); }
        try
        {
            var (baseUrl, http, ownsClient) = await EnsureMapBackendAsync(cancellation).ConfigureAwait(false);
            try
            {
                string url = $"{baseUrl}/api/map?id={Uri.EscapeDataString(areaId.Trim())}&seed={seed.ToString(CultureInfo.InvariantCulture)}";
                if (level is int value) url += "&level=" + value.ToString(CultureInfo.InvariantCulture);
                using var response = await http.GetAsync(url, cancellation).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string? error = null;
                    try
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.TryGetProperty("error", out var element)) error = element.GetString();
                    }
                    catch (JsonException) { }
                    return new(null, error ?? L.Text("The map viewer returned {0}.", (int)response.StatusCode));
                }
                var map = JsonSerializer.Deserialize<WebMapData>(body, MapJson)
                    ?? throw new InvalidDataException(L.Text("The map viewer returned an empty map."));
                if (MapBackendOverride is null && _mapHelper?.CheckoutHead is { } head)
                    map = map with { CheckoutCommit = head.Commit, HasTrackedChanges = head.HasTrackedChanges };
                return new(map, null);
            }
            finally
            {
                if (ownsClient) http.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return new(null, null, Cancelled: true);
        }
        catch (TaskCanceledException)
        {
            return new(null, L.Text("The map viewer did not answer in time."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or ArgumentException or HttpRequestException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            return new(null, e.Message);
        }
        finally { _mapViewerGate.Release(); }
    }

    async Task<(string BaseUrl, HttpClient Http, bool OwnsClient)> EnsureMapBackendAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (MapBackendOverride is { } factory)
        {
            var backend = await factory(cancellation).ConfigureAwait(false);
            return (backend.BaseUrl.TrimEnd('/'), backend.Http, true);
        }
        if (!MapViewerHelper.IsAvailable(RepoPath))
            throw new InvalidOperationException(L.Text("The map viewer needs a source checkout with the terrain generator and extracted game data (data/game-files.zip and data/tables/WorldAreas.json)."));
        if (_mapProcess is { HasExited: false } && _mapHttp is not null && !string.IsNullOrEmpty(_mapBaseUrl))
            return (_mapBaseUrl!, _mapHttp!, false);
        StopMapBackend();
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) throw new InvalidOperationException(L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text("Build map viewer")).ConfigureAwait(false))
            throw new InvalidOperationException(L.Text("Another operation is running."));
        try
        {
            SetProgress(L.Text("Building the map viewer helper:"));
            AppendOutput("Preparing the map viewer helper (builds against the checkout's generator):");
            _mapHelper = await MapViewerHelper.BuildAsync(RepoPath, SettingsStore.DataDirectory, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string baseUrl = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = RepoPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(_mapHelper.AssemblyPath);
            start.Environment["MAP_VIEWER_PORT"] = port.ToString(CultureInfo.InvariantCulture);
            start.Environment["Logging__LogLevel__Default"] = "Warning";
            start.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
            lock (_mapHelperOutput) _mapHelperOutput.Clear();
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => AppendHelperOutput(e.Data);
            process.ErrorDataReceived += (_, e) => AppendHelperOutput(e.Data);
            if (!process.Start()) throw new InvalidOperationException(L.Text("The map viewer helper failed to start."));
            _mapProcess = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            bool ready = false;
            try
            {
                for (int attempt = 0; attempt < 300 && !ready; attempt++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (process.HasExited)
                        throw new InvalidOperationException(L.Text("The map viewer helper failed to start: {0}", HelperError()));
                    try
                    {
                        using var response = await http.GetAsync(baseUrl + "/api/areas", cancellation).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode) ready = true;
                    }
                    catch (HttpRequestException) { }
                    if (!ready) await Task.Delay(100, cancellation).ConfigureAwait(false);
                }
                if (!ready) throw new InvalidOperationException(L.Text("The map viewer helper did not become ready."));
            }
            catch
            {
                http.Dispose();
                throw;
            }
            _mapHttp = http;
            _mapBaseUrl = baseUrl;
            AppendOutput($"Map viewer helper ready at {baseUrl}");
            return (baseUrl, http, false);
        }
        catch
        {
            StopMapBackend();
            throw;
        }
        finally { Leave(); }
    }

    void AppendHelperOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_mapHelperOutput)
        {
            if (_mapHelperOutput.Length > 8000) _mapHelperOutput.Remove(0, _mapHelperOutput.Length - 4000);
            _mapHelperOutput.AppendLine(line.Trim());
        }
    }

    string HelperError()
    {
        lock (_mapHelperOutput)
        {
            string text = _mapHelperOutput.ToString().Trim();
            return text.Length > 600 ? "…" + text[^600..] : text.Length > 0 ? text : L.Text("no output");
        }
    }

    void StopMapBackend()
    {
        Process? process = _mapProcess;
        _mapProcess = null;
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        finally { process?.Dispose(); }
        _mapHttp?.Dispose();
        _mapHttp = null;
        _mapBaseUrl = null;
        _mapHelper?.Dispose();
        _mapHelper = null;
    }
}
