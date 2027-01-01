using System.Globalization;
using System.Security.Cryptography;
using Launcher.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Waypoint.Web.Pages;

public partial class MapViewer : IDisposable
{
    const string CanvasId = "map-canvas";
    sealed record MapRequestState(string AreaId, string Seed, string Level);

    WebMapStatus? _status;
    IReadOnlyList<WebMapArea> _sortedAreas = [];
    IReadOnlyList<WebMapArea> _visibleAreas = [];
    string _areaQuery = "";
    string _areaSort = "id";
    string _selectedAreaId = "";
    string _seedText = "1";
    string _levelText = "";
    string _listFilter = "";
    bool _showMarkersTab;
    WebMapLayers _layers = new();
    WebMapData? _map;
    IReadOnlyList<WebMapMarker> _markers = [];
    IReadOnlyList<WebMapListEntry> _entries = [];
    WebMapMarkerDetails? _details;
    (string Kind, int Index)? _selectedMarker;
    string? _highlight;
    string? _statusText;
    string? _error;
    string? _seedNotice;
    bool _loading = true;
    bool _busy;
    bool _started;
    bool _disposed;
    bool _setMapPending;
    bool _syncPending;
    (int X, int Y)? _pendingCenter;
    readonly Stack<MapRequestState> _history = new();
    MapRequestState? _currentRequest;
    DotNetObjectReference<MapViewer>? _dotNetRef;
    readonly CancellationTokenSource _stop = new();

    static bool ExceptionFilter(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or InvalidOperationException or ArgumentException or HttpRequestException or TaskCanceledException
        or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or TimeoutException;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && !_started)
        {
            _started = true;
            _layers = Runtime.MapLayers;
            _dotNetRef = DotNetObjectReference.Create(this);
            await LoadAreasAsync();
        }
        await FlushMapAsync();
    }

    async Task LoadAreasAsync()
    {
        _loading = true;
        try
        {
            _status = await Runtime.MapStatusAsync(_stop.Token);
            if (_status is { Available: true } status)
            {
                _sortedAreas = WebMapAreas.Sort(status.Areas, _areaSort == "name");
                RefreshVisibleAreas();
                _selectedAreaId = _visibleAreas.FirstOrDefault()?.Id ?? "";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (ExceptionFilter(e)) { _error = e.Message; }
        finally
        {
            _loading = false;
            if (!_disposed) StateHasChanged();
        }
    }

    async Task FlushMapAsync()
    {
        if (_disposed) return;
        if (_setMapPending && _map is not null && _dotNetRef is not null)
        {
            _setMapPending = false;
            _syncPending = false;
            _pendingCenter = null;
            try { await JS.InvokeVoidAsync("waypointMapSetMap", CanvasId, _map, _markers, _layers, _dotNetRef); }
            catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException or JSException) { return; }
        }
        if (_syncPending && _map is not null)
        {
            _syncPending = false;
            try
            {
                await JS.InvokeVoidAsync("waypointMapUpdate", CanvasId, _markers, _layers, _highlight,
                    _selectedMarker?.Kind, _selectedMarker?.Index ?? 0);
                if (_pendingCenter is { } center)
                {
                    _pendingCenter = null;
                    await JS.InvokeVoidAsync("waypointMapCenterOn", CanvasId, center.X, center.Y);
                }
            }
            catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException or JSException) { }
        }
    }

    IReadOnlyList<WebMapArea> FilteredAreas() => _areaQuery.Trim().Length == 0
        ? _sortedAreas
        : _sortedAreas.Where(a => WebMapAreas.Matches(a, _areaQuery)).ToList();

    void RefreshVisibleAreas() => _visibleAreas = FilteredAreas();

    string? ResolveAreaId()
    {
        if (!string.IsNullOrWhiteSpace(_selectedAreaId) && _visibleAreas.Any(a => a.Id.Equals(_selectedAreaId, StringComparison.OrdinalIgnoreCase)))
            return _selectedAreaId;
        return WebMapAreas.Resolve(_visibleAreas, _areaQuery)?.Id ?? _visibleAreas.FirstOrDefault()?.Id;
    }

    void Fail(string text) => _error = text;

    void AreaQueryChanged(ChangeEventArgs e)
    {
        _areaQuery = e.Value?.ToString() ?? "";
        RefreshVisibleAreas();
        if (_visibleAreas.All(a => !a.Id.Equals(_selectedAreaId, StringComparison.OrdinalIgnoreCase)))
        {
            var resolved = WebMapAreas.Resolve(_visibleAreas, _areaQuery);
            _selectedAreaId = resolved?.Id ?? _visibleAreas.FirstOrDefault()?.Id ?? "";
        }
    }

    void AreaSelected(ChangeEventArgs e) => _selectedAreaId = e.Value?.ToString() ?? "";

    void AreaSortChanged(ChangeEventArgs e)
    {
        _areaSort = e.Value?.ToString() == "name" ? "name" : "id";
        _sortedAreas = WebMapAreas.Sort(_status?.Areas ?? [], _areaSort == "name");
        RefreshVisibleAreas();
        if (_visibleAreas.All(a => !a.Id.Equals(_selectedAreaId, StringComparison.OrdinalIgnoreCase)))
            _selectedAreaId = _visibleAreas.FirstOrDefault()?.Id ?? "";
    }

    void RandomSeed() => _seedText = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString(CultureInfo.InvariantCulture);

    void SeedInput(ChangeEventArgs e) => _seedText = e.Value?.ToString() ?? "";

    void LevelInput(ChangeEventArgs e) => _levelText = e.Value?.ToString() ?? "";

    async Task SeedKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Enter") await GenerateAsync();
    }

    async Task GenerateAsync()
    {
        if (_busy) return;
        await GenerateCurrentAsync(preserveHistory: false);
    }

    async Task<bool> GenerateCurrentAsync(bool preserveHistory)
    {
        if (_busy) return false;
        string? areaId = ResolveAreaId();
        if (string.IsNullOrWhiteSpace(areaId))
        {
            Fail(L.Text("Select an area."));
            return false;
        }
        if (!uint.TryParse(_seedText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint seed))
        {
            Fail(L.Text("Enter a valid seed and area level."));
            return false;
        }
        int? level = null;
        string levelText = _levelText.Trim();
        if (levelText.Length > 0)
        {
            if (!int.TryParse(levelText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed is < 1 or > 100)
            {
                Fail(L.Text("Enter a valid seed and area level."));
                return false;
            }
            level = parsed;
        }
        _busy = true;
        _error = null;
        _seedNotice = null;
        StateHasChanged();
        try
        {
            var result = await Runtime.GenerateMapAsync(areaId, seed, level, _stop.Token);
            if (result.Cancelled) return false;
            if (result.Error is not null || result.Map is null)
            {
                Fail(result.Error ?? L.Text("The map viewer returned an empty map."));
                return false;
            }
            ApplyMap(result.Map, seed, level, preserveHistory);
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception e) when (ExceptionFilter(e))
        {
            Fail(e.Message);
            return false;
        }
        finally { _busy = false; }
    }

    void ApplyMap(WebMapData map, uint requestedSeed, int? requestedLevel, bool preserveHistory)
    {
        _map = map;
        _selectedAreaId = _status?.Areas.FirstOrDefault(a => a.Id.Equals(map.Id, StringComparison.OrdinalIgnoreCase))?.Id ?? map.Id;
        _seedText = (map.Seed ?? requestedSeed).ToString(CultureInfo.InvariantCulture);
        _levelText = (map.Level ?? requestedLevel)?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (!preserveHistory) _history.Clear();
        _currentRequest = new MapRequestState(_selectedAreaId, _seedText, _levelText);
        _markers = WebMapPresentation.CreateMarkers(map, _layers);
        _details = null;
        _selectedMarker = null;
        _highlight = null;
        _pendingCenter = null;
        RebuildEntries();
        _statusText = map.Warnings is { Count: > 0 } warnings ? string.Join("; ", warnings) : "";
        uint actualSeed = map.Seed ?? requestedSeed;
        uint shownRequested = map.RequestedSeed ?? requestedSeed;
        _seedNotice = shownRequested != actualSeed ? L.Text("Seed {0} was replaced with {1}.", shownRequested, actualSeed) : null;
        _setMapPending = true;
        _syncPending = false;
    }

    void RebuildEntries()
    {
        if (_map is null) { _entries = []; return; }
        _entries = _showMarkersTab
            ? WebMapPresentation.MarkerEntries(_markers, _listFilter)
            : WebMapPresentation.TileEntries(_map, _layers, _listFilter);
    }

    void ShowTilesTab()
    {
        if (_showMarkersTab) { _showMarkersTab = false; RebuildEntries(); }
    }

    void ShowMarkersTab()
    {
        if (!_showMarkersTab) { _showMarkersTab = true; RebuildEntries(); }
    }

    void ListFilterChanged(ChangeEventArgs e)
    {
        _listFilter = e.Value?.ToString() ?? "";
        RebuildEntries();
    }

    void SelectEntry(WebMapListEntry entry)
    {
        if (_busy || _map is null) return;
        if (entry.Path is not null)
        {
            _highlight = entry.Path;
            _selectedMarker = null;
            _details = null;
            _pendingCenter = null;
            _statusText = entry.Path;
            _syncPending = true;
            return;
        }
        if (entry.Kind is { } kind && entry.Index is int index)
            SelectMarkerCore(kind, index, center: true, fromCanvas: false);
    }

    void SelectMarkerCore(string kind, int index, bool center, bool fromCanvas)
    {
        if (_map is null) return;
        var marker = _markers.FirstOrDefault(m => m.Kind == kind && m.Index == index);
        if (marker is null) return;
        var details = WebMapPresentation.MarkerDetails(_map, _markers, kind, index, _layers.InternalMarkers);
        if (details is null) return;
        _selectedMarker = (kind, index);
        _details = details;
        _highlight = null;
        _showMarkersTab = true;
        RebuildEntries();
        if (!_entries.Any(e => e.Kind == kind && e.Index == index) && _listFilter.Length > 0)
        {
            _listFilter = "";
            RebuildEntries();
        }
        _statusText = fromCanvas ? $"{marker.Label} ({marker.X}, {marker.Y})" : $"{marker.Caption} ({marker.X}, {marker.Y})";
        _pendingCenter = center ? (marker.X, marker.Y) : null;
        _syncPending = true;
    }

    [JSInvokable]
    public void MarkerFromCanvas(string kind, int index)
    {
        if (_disposed || _map is null) return;
        SelectMarkerCore(kind, index, center: false, fromCanvas: true);
        StateHasChanged();
    }

    [JSInvokable]
    public void TileFromCanvas(string? path, int x, int y)
    {
        if (_disposed) return;
        if (_map is null || string.IsNullOrWhiteSpace(path))
        {
            _selectedMarker = null;
            _details = null;
            _highlight = null;
            _pendingCenter = null;
            _statusText = "";
            _syncPending = true;
            StateHasChanged();
            return;
        }
        var tile = _map.Tiles?.FirstOrDefault(t => t.X == x && t.Y == y && string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase))
            ?? _map.Tiles?.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));
        if (tile is null || MapContent.IsBlankTile(tile.Path))
        {
            _selectedMarker = null;
            _details = null;
            _highlight = null;
            _pendingCenter = null;
            _statusText = "";
            _syncPending = true;
            StateHasChanged();
            return;
        }
        _highlight = tile.Path;
        _selectedMarker = null;
        _details = null;
        _pendingCenter = null;
        _showMarkersTab = false;
        RebuildEntries();
        if (!_entries.Any(e => String.Equals(e.Path, tile.Path, StringComparison.OrdinalIgnoreCase)) && _listFilter.Length > 0)
        {
            _listFilter = "";
            RebuildEntries();
        }
        _statusText = $"{tile.Path} ({tile.X}, {tile.Y}) · {tile.Orientation} · {tile.Height}";
        _syncPending = true;
        StateHasChanged();
    }

    void CloseMarker()
    {
        _details = null;
        _pendingCenter = null;
    }

    async Task CopyMapDetailsAsync()
    {
        if (_map is null) return;
        string text = WebMapPresentation.FormatDetails(_map);
        try
        {
            bool ok = await JS.InvokeAsync<bool>("waypointCopy", text);
            _statusText = ok ? L.Text("Map details copied.") : L.Text("Could not copy to clipboard.");
        }
        catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException or JSException)
        {
            _statusText = L.Text("Could not copy to clipboard.");
        }
    }

    async Task CopyMarkerIdAsync()
    {
        if (string.IsNullOrWhiteSpace(_details?.MarkerId)) return;
        try
        {
            bool ok = await JS.InvokeAsync<bool>("waypointCopy", _details.MarkerId);
            _statusText = ok ? L.Text("Map details copied.") : L.Text("Could not copy to clipboard.");
        }
        catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException or JSException)
        {
            _statusText = L.Text("Could not copy to clipboard.");
        }
    }

    bool CanOpenDestination => _details?.DestinationId is { Length: > 0 } destination
        && _status?.Areas.Any(a => a.Id.Equals(destination, StringComparison.OrdinalIgnoreCase)) == true;

    async Task OpenDestinationAsync()
    {
        if (_busy || _currentRequest is not { } previous || _details?.DestinationId is not { Length: > 0 } destination) return;
        if (await OpenRequestAsync(new MapRequestState(destination, previous.Seed, ""), preserveHistory: true))
            _history.Push(previous);
    }

    async Task BackAsync()
    {
        if (_busy || _history.Count == 0) return;
        var previous = _history.Peek();
        if (await OpenRequestAsync(previous, preserveHistory: true))
            _history.Pop();
    }

    async Task<bool> OpenRequestAsync(MapRequestState request, bool preserveHistory)
    {
        var area = _status?.Areas.FirstOrDefault(a => a.Id.Equals(request.AreaId, StringComparison.OrdinalIgnoreCase));
        if (area is null) return false;
        string oldQuery = _areaQuery, oldArea = _selectedAreaId, oldSeed = _seedText, oldLevel = _levelText;
        _areaQuery = "";
        RefreshVisibleAreas();
        _selectedAreaId = area.Id;
        _seedText = request.Seed;
        _levelText = request.Level;
        if (await GenerateCurrentAsync(preserveHistory)) return true;
        _areaQuery = oldQuery;
        _selectedAreaId = oldArea;
        _seedText = oldSeed;
        _levelText = oldLevel;
        RefreshVisibleAreas();
        StateHasChanged();
        return false;
    }

    async Task FitAsync()
    {
        try { await JS.InvokeVoidAsync("waypointMapFit", CanvasId); }
        catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException or JSException) { }
    }

    void SetLayer(WebMapLayers layers)
    {
        _layers = layers;
        Runtime.SaveMapLayers(_layers);
        if (_map is null) return;
        _markers = WebMapPresentation.CreateMarkers(_map, _layers);
        if (_selectedMarker is { } selected)
        {
            if (!_markers.Any(m => m.Kind == selected.Kind && m.Index == selected.Index))
            {
                _selectedMarker = null;
                _details = null;
                _pendingCenter = null;
            }
            else if (_details is not null)
            {
                _details = WebMapPresentation.MarkerDetails(_map, _markers, selected.Kind, selected.Index, _layers.InternalMarkers);
            }
        }
        RebuildEntries();
        _syncPending = true;
    }

    void WalkLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { Walkability = e.Value is true });
    void GridLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { Grid = e.Value is true });
    void MarkersLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { Markers = e.Value is true });
    void LinksLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { TeleportLinks = e.Value is true });
    void PacksLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { MonsterPacks = e.Value is true });
    void EncountersLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { Encounters = e.Value is true });
    void InternalLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { InternalMarkers = e.Value is true });
    void AllTilesLayerChanged(ChangeEventArgs e) => SetLayer(_layers with { AllTiles = e.Value is true });

    bool IsSelected(WebMapListEntry entry) => entry.Path is not null
        ? string.Equals(entry.Path, _highlight, StringComparison.OrdinalIgnoreCase)
        : entry.Kind == _selectedMarker?.Kind && entry.Index == _selectedMarker?.Index;

    string? MapTitle => _map is null ? null
        : $"{_map.Area} · {_map.Id} · {_map.Seed?.ToString(CultureInfo.InvariantCulture) ?? _seedText}";

    string? ContentNotice
    {
        get
        {
            if (_map is null || (!_layers.MonsterPacks && !_layers.Encounters)) return null;
            var messages = new List<string>();
            if (_layers.MonsterPacks) messages.Add(L.Text("Monster pack anchors: {0}", _map.PackAnchors?.Count ?? 0));
            if (_layers.Encounters) messages.Add(L.Text("Encounter anchors: {0}", _map.Encounters?.Count ?? 0));
            messages.Add(L.Text("Authored anchors only; actual spawns may differ. Scattered monsters are not shown."));
            if (_layers.MonsterPacks && _map.PackWarnings is { Count: > 0 })
                messages.Add(L.Text("Monster pack data unavailable or incomplete: {0}", string.Join("; ", _map.PackWarnings)));
            return string.Join(" · ", messages);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _stop.Dispose();
        _dotNetRef?.Dispose();
    }
}
