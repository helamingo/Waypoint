using System.Globalization;
using System.Text;
using Launcher.Core;
using Launcher.Core.LootFilter;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace Waypoint.Web.Pages;

public partial class LootFilter
{
    FilterEditor? _editor;
    bool _loading;
    bool _busy;
    string? _error;
    string? _message;
    bool _messageOk;
    string _search = "";
    int _sectionIndex;
    string? _ruleId;
    string _name = "";
    string _newItem = "";
    string? _itemProblem;
    IReadOnlyList<EditorDrop> _preview = [];
    int _previewLevel = 83;
    string _itemText = "";
    int _itemLevel = 83;
    EditorItem? _itemResult;
    string _importText = "";
    string _importName = "";
    string? _soundNote;
    string? _writtenFile;
    string? _deleteToken;
    string? _deleteTarget;
    string _deleteName = "";
    string? _deleteSoundToken;
    string? _deleteSoundName;

    static bool ExceptionFilter(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or InvalidOperationException or ArgumentException or HttpRequestException or TaskCanceledException
        or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or TimeoutException;

    protected override async Task OnInitializedAsync()
    {
        _loading = true;
        try
        {
            _editor = await Runtime.OpenLootFilterAsync();
            _editor = await Runtime.ReadLootFilterSoundsAsync();
            Sync();
        }
        catch (Exception e) when (ExceptionFilter(e))
        {
            _error = e.Message;
        }
        finally { _loading = false; }
    }

    void Sync()
    {
        if (_editor is null) return;
        _name = _editor.Custom.Name;
        if (_sectionIndex < 0 || _sectionIndex >= _editor.Sections.Count) _sectionIndex = 0;
        if (_ruleId is not null && _editor.Rule(_ruleId) is null) _ruleId = null;
    }

    IReadOnlyList<object> Rows
    {
        get
        {
            if (_editor is null) return [];
            string q = _search.Trim();
            if (q.Length > 0) return _editor.Search(q);
            if (_editor.Sections.Count == 0) return [];
            return _editor.Sections[Math.Clamp(_sectionIndex, 0, _editor.Sections.Count - 1)].Rows;
        }
    }

    EditorRule? SelectedRule => _editor?.Rule(_ruleId);

    string? SelectedStrictnessAbout
    {
        get
        {
            if (_editor is null) return null;
            return FilterSources.Strictness.FirstOrDefault(s => s.Id == _editor.Custom.Strictness).About is { Length: > 0 } about
                ? L.Text(about) : null;
        }
    }

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }

    void Succeed(string text)
    {
        _messageOk = true;
        _message = text;
    }

    async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        _error = null;
        try { await action(); }
        catch (Exception e) when (ExceptionFilter(e)) { Fail(e.Message); }
        finally { _busy = false; }
    }

    async Task SaveEditsAsync()
    {
        if (_editor is null) return;
        _editor = await Runtime.SaveLootFilterAsync();
    }

    async Task EditAsync(Action action)
    {
        _message = null;
        _error = null;
        try
        {
            action();
            await SaveEditsAsync();
            Sync();
        }
        catch (Exception e) when (ExceptionFilter(e)) { Fail(e.Message); }
    }

    async Task FilterSelected(ChangeEventArgs e)
    {
        if (_editor is null || _busy) return;
        string id = e.Value?.ToString() ?? "";
        if (id == _editor.Id) return;
        _deleteToken = null;
        await RunAsync(async () =>
        {
            _editor = await Runtime.OpenLootFilterAsync(id);
            _ruleId = null;
            _search = "";
            _writtenFile = null;
            _sectionIndex = 0;
            Sync();
        });
    }

    Task NewFilterAsync(bool copy) => RunAsync(async () =>
    {
        _deleteToken = null;
        _editor = await Runtime.NewLootFilterAsync(copy);
        _ruleId = null;
        _search = "";
        _writtenFile = null;
        _sectionIndex = 0;
        Sync();
    });

    async Task RequestDelete()
    {
        if (_editor is null || _editor.Filters.Count <= 1) return;
        _message = null;
        var state = await Auth.GetAuthenticationStateAsync();
        string user = state.User.Identity?.Name ?? "web";
        _deleteTarget = _editor.Id;
        _deleteName = _editor.Custom.Name;
        _deleteToken = Confirmations.Create("lootfilter:delete", _deleteTarget, user);
    }

    void CancelDelete()
    {
        _deleteToken = null;
        _deleteTarget = null;
    }

    async Task ConfirmDeleteAsync()
    {
        if (_deleteToken is not { } token || _deleteTarget is not { } target || _editor is null) return;
        _deleteToken = null;
        var state = await Auth.GetAuthenticationStateAsync();
        string user = state.User.Identity?.Name ?? "web";
        if (!Confirmations.Consume(token, "lootfilter:delete", target, user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        await RunAsync(async () =>
        {
            _editor = await Runtime.DeleteLootFilterAsync();
            _ruleId = null;
            _writtenFile = null;
            Sync();
            Succeed(L.Text("Filter deleted."));
        });
    }

    Task RenameAsync() => RunAsync(async () =>
    {
        _editor = await Runtime.RenameLootFilterAsync(_name);
        Sync();
    });

    Task StrictnessChanged(ChangeEventArgs e)
    {
        string strictness = e.Value?.ToString() ?? "";
        if (_editor is null || strictness == _editor.Custom.Strictness) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            _editor = await Runtime.SetLootFilterStrictnessAsync(strictness);
            _ruleId = null;
            _sectionIndex = 0;
            Sync();
        });
    }

    Task TemporaryBeamsChanged(ChangeEventArgs e)
    {
        bool value = e.Value is bool b && b;
        if (_editor is null) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            _editor.Custom.TemporaryBeams = value;
            _editor.Edited();
            await SaveEditsAsync();
        });
    }

    Task SaveAsync() => RunAsync(async () =>
    {
        _editor = await Runtime.SaveLootFilterAsync();
        Succeed(L.Text("Filter saved."));
    });

    Task WriteAsync() => RunAsync(async () =>
    {
        var result = await Runtime.WriteLootFilterAsync();
        _writtenFile = Path.GetFileName(result.File);
        _messageOk = true;
        _message = FilterEditorTexts.Written(result);
    });

    void SectionChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), out int index)) _sectionIndex = Math.Max(0, index);
        _ruleId = null;
    }

    void SelectRule(EditorRule rule)
    {
        _ruleId = rule.Id;
        _newItem = "";
        _itemProblem = null;
        _message = null;
    }

    Task SetActionAsync(EditorRule rule, string action) => EditAsync(() => rule.Action = action);
    Task ResetRuleAsync(EditorRule rule) => EditAsync(rule.Reset);

    Task FontSizeChanged(EditorRule rule, ChangeEventArgs e)
    {
        if (!int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) || size is < 1 or > 200) return Task.CompletedTask;
        return EditAsync(() => rule.Set("SetFontSize", size.ToString(CultureInfo.InvariantCulture)));
    }

    Task ColorChanged(EditorRule rule, string keyword, ChangeEventArgs e)
    {
        if (!TryParseHex(e.Value?.ToString(), out byte r, out byte g, out byte b)) return Task.CompletedTask;
        var previous = FilterColor.Parse(rule.Line(keyword));
        return EditAsync(() => rule.SetColor(keyword, new FilterColor(r, g, b, previous?.A ?? 255)));
    }

    Task ClearColor(EditorRule rule, string keyword) => EditAsync(() => rule.SetColor(keyword, null));

    Task SoundChanged(EditorRule rule, ChangeEventArgs e)
    {
        string value = e.Value?.ToString() ?? "";
        bool file = value.StartsWith(FilterEditorTexts.File, StringComparison.Ordinal);
        string? id = file || value.Length == 0 ? null : value;
        string? own = file ? value[FilterEditorTexts.File.Length..] : null;
        return EditAsync(() => rule.SetSound(id, own, rule.Look.Volume));
    }

    Task VolumeChanged(EditorRule rule, ChangeEventArgs e)
    {
        if (!int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int volume)) return Task.CompletedTask;
        volume = Math.Clamp(volume, 0, FilterLook.MaxVolume);
        var look = rule.Look;
        if (look.OwnSound is null && look.Sound is null) return Task.CompletedTask;
        return EditAsync(() => rule.SetSound(look.OwnSound is null ? look.Sound : null, look.OwnSound, volume));
    }

    Task IconColorChanged(EditorRule rule, ChangeEventArgs e)
    {
        string value = e.Value?.ToString() ?? "";
        string? color = value.Length == 0 ? null : value;
        return EditAsync(() => rule.SetIcon(rule.Look.IconSize, color, rule.Look.IconShape ?? "Circle"));
    }

    Task IconShapeChanged(EditorRule rule, ChangeEventArgs e)
    {
        if (rule.Look.IconColor is not { } color) return Task.CompletedTask;
        return EditAsync(() => rule.SetIcon(rule.Look.IconSize, color, e.Value?.ToString() ?? "Circle"));
    }

    Task IconSizeChanged(EditorRule rule, ChangeEventArgs e)
    {
        if (rule.Look.IconColor is not { } color) return Task.CompletedTask;
        if (!int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int size)) return Task.CompletedTask;
        return EditAsync(() => rule.SetIcon(size, color, rule.Look.IconShape ?? "Circle"));
    }

    Task BeamChanged(EditorRule rule, ChangeEventArgs e)
    {
        string value = e.Value?.ToString() ?? "";
        string? color = value.Length == 0 ? null : value;
        return EditAsync(() => rule.SetBeam(color, rule.Look.BeamTemporary));
    }

    Task BeamTempChanged(EditorRule rule, ChangeEventArgs e)
    {
        if (rule.Look.Beam is not { } beam) return Task.CompletedTask;
        bool temp = e.Value is bool b && b;
        return EditAsync(() => rule.SetBeam(beam, temp));
    }

    Task NumberOperatorChanged(EditorRule rule, string keyword, ChangeEventArgs e)
    {
        var current = rule.Numbers.FirstOrDefault(n => n.Keyword == keyword);
        if (current is null) return Task.CompletedTask;
        string op = e.Value?.ToString() ?? ">=";
        return EditAsync(() => rule.SetNumber(keyword, op, current.Number));
    }

    Task NumberValueChanged(EditorRule rule, string keyword, ChangeEventArgs e)
    {
        var current = rule.Numbers.FirstOrDefault(n => n.Keyword == keyword);
        if (current is null) return Task.CompletedTask;
        string number = (e.Value?.ToString() ?? "").Trim();
        return EditAsync(() => rule.SetNumber(keyword, current.Operator, number));
    }

    Task AddItemAsync(EditorRule rule)
    {
        if (_editor is null) return Task.CompletedTask;
        string text = _newItem.Trim();
        if (text.Length == 0) return Task.CompletedTask;
        var (item, problem) = _editor.Check(rule, text);
        _itemProblem = problem;
        if (item is null) return Task.CompletedTask;
        _newItem = "";
        return EditAsync(() => rule.AddItem(item));
    }

    Task RemoveItemAsync(EditorRule rule, string item) => EditAsync(() => rule.RemoveItems([item]));

    Task PreviewAsync(string preset) => RunAsync(async () =>
    {
        _preview = await Runtime.PreviewLootFilterAsync(preset, 20, Math.Clamp(_previewLevel, 1, 100), Environment.TickCount);
    });

    Task AddOwnRuleAsync() => EditAsync(() =>
    {
        if (_editor is null) return;
        _editor.Custom.OwnRules.Insert(0, new OwnRule { Text = "Show\n\tBaseType == \"Divine Orb\"\n\tSetFontSize 45" });
        _editor.Edited();
    });

    Task OwnRuleTextChangedAsync(OwnRule ownRule, ChangeEventArgs e) => EditAsync(() =>
    {
        ownRule.Text = e.Value?.ToString() ?? "";
        _editor?.Edited();
    });

    Task RemoveOwnRuleAsync(OwnRule ownRule) => EditAsync(() =>
    {
        if (_editor is null) return;
        _editor.Custom.OwnRules.Remove(ownRule);
        _editor.Edited();
    });

    Task CheckItemAsync() => RunAsync(async () =>
    {
        _itemResult = null;
        _itemResult = await Runtime.IdentifyLootFilterItemAsync(_itemText, Math.Clamp(_itemLevel, 1, 100));
    });

    void SelectItemRule(EditorRule rule)
    {
        _ruleId = rule.Id;
        _search = "";
    }

    async Task PlaySoundAsync(EditorRule rule)
    {
        string? url = rule.Look.OwnSound is { Length: > 0 } own
            ? "/lootfilter/sound-file?name=" + Uri.EscapeDataString(own)
            : rule.Look.Sound is { Length: > 0 } sound
                ? "/lootfilter/sound?id=" + Uri.EscapeDataString(sound)
                : null;
        if (url is null) return;
        _soundNote = null;
        try
        {
            string error = await JS.InvokeAsync<string>("waypointPlaySound", url, rule.Look.Volume);
            if (!string.IsNullOrEmpty(error)) _soundNote = L.Text("Alert sounds are not available: {0}", error);
        }
        catch (Exception e) when (e is JSException or InvalidOperationException or TaskCanceledException)
        {
            _soundNote = L.Text("Alert sounds are not available: {0}", e.Message);
        }
    }

    Task UploadSoundAsync(InputFileChangeEventArgs e)
    {
        if (_busy) return Task.CompletedTask;
        if (e.File.Size > 10_000_000)
        {
            Fail(L.Text("The sound file is larger than 10 MB."));
            return Task.CompletedTask;
        }
        return RunAsync(async () =>
        {
            await using var stream = e.File.OpenReadStream(10_000_000);
            string message = await Runtime.UploadLootFilterSoundAsync(e.File.Name, stream, e.File.Size, await UserName());
            _editor = await Runtime.ReadLootFilterSoundsAsync();
            Sync();
            Succeed(message);
        });
    }

    async Task RequestDeleteSound(string name)
    {
        _message = null;
        string user = await UserName();
        _deleteSoundName = name;
        _deleteSoundToken = Confirmations.Create("lootfilter:sound-delete", name, user);
    }

    void CancelDeleteSound()
    {
        _deleteSoundToken = null;
        _deleteSoundName = null;
    }

    async Task ConfirmDeleteSoundAsync()
    {
        if (_deleteSoundToken is not { } token || _deleteSoundName is not { } name) return;
        _deleteSoundToken = null;
        await RunAsync(async () =>
        {
            string user = await UserName();
            if (!Confirmations.Consume(token, "lootfilter:sound-delete", name, user))
                throw new InvalidOperationException(L.Text("The confirmation expired or belongs to another session. Request it again."));
            string message = await Runtime.DeleteLootFilterSoundAsync(name, user);
            _editor = await Runtime.ReadLootFilterSoundsAsync();
            _deleteSoundName = null;
            Sync();
            Succeed(message);
        });
    }

    async Task<string> UserName() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "web";

    Task ImportPastedAsync() => ImportAsync(_importText, string.IsNullOrWhiteSpace(_importName) ? "Imported" : _importName);

    async Task ImportFileAsync(InputFileChangeEventArgs e)
    {
        if (_busy) return;
        if (e.File.Size > 8_000_000)
        {
            Fail(L.Text("The filter file is larger than 8 MB."));
            return;
        }
        await RunAsync(async () =>
        {
            await using var stream = e.File.OpenReadStream(8_000_000);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = await reader.ReadToEndAsync();
            await ImportCoreAsync(text, e.File.Name);
        });
    }

    Task ImportAsync(string text, string name) => RunAsync(() => ImportCoreAsync(text, name));

    async Task ImportCoreAsync(string text, string name)
    {
        var result = await Runtime.ImportLootFilterTextAsync(text, name);
        _ruleId = null;
        _search = "";
        _sectionIndex = 0;
        _writtenFile = result.File is not null ? Path.GetFileName(result.File) : null;
        Sync();
        _messageOk = true;
        _message = result.File is not null ? FilterEditorTexts.Written(result) : L.Text("Filter imported into the editor.");
    }

    static bool TryParseHex(string? text, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        string value = (text ?? "").Trim().TrimStart('#');
        if (value.Length != 6) return false;
        return byte.TryParse(value[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
            && byte.TryParse(value[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
            && byte.TryParse(value[4..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    static string Hex(FilterColor? color) => color is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "#000000";

    static string Rgba(FilterColor color, byte? alpha = null) =>
        $"rgba({color.R},{color.G},{color.B},{((alpha ?? color.A) / 255.0).ToString("0.###", CultureInfo.InvariantCulture)})";

    static string SampleStyle(EditorRule rule)
    {
        var look = rule.Look;
        var parts = new List<string>
        {
            $"color:{Rgba(look.LabelText)}",
            $"background:{Rgba(look.LabelBack)}",
            $"font-size:{Math.Clamp(look.LabelSize, 10, 18).ToString("0.#", CultureInfo.InvariantCulture)}px",
        };
        if (look.Border is { } border) parts.Add($"border:1px solid {Rgba(border)}");
        return string.Join(";", parts);
    }

    static string StateLabel(EditorRule rule) => rule.Action switch
    {
        "Show" or "Minimal" => L.Text("Show"),
        "Hide" => L.Text("Hide"),
        _ => L.Text("Off"),
    };

    string SoundValue(EditorRule rule) => rule.Look.OwnSound is { } own
        ? FilterEditorTexts.File + own
        : rule.Look.Sound ?? "";

    List<KeyValuePair<string, string>> SoundsFor(EditorRule rule) =>
        FilterEditorTexts.Sounds(_editor?.SoundFiles ?? [], rule.Look.OwnSound);
}
