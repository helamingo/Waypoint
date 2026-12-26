using System.Text.Json;

namespace Waypoint.Web;

/// <summary>Small panel-level preferences kept beside the admin store and audit log. Never holds passwords or tokens:
/// the Steam account name is only used to reuse DepotDownloader's own remembered sign-in; the sign-in itself stays in
/// DepotDownloader's isolated storage.</summary>
public sealed class WebSettingsStore
{
    sealed record Data(string? SteamAccount = null);

    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    readonly object _gate = new();
    readonly string _path;
    string? _steamAccount;

    public WebSettingsStore(string dataDirectory)
    {
        _path = System.IO.Path.Combine(dataDirectory, "web-settings.json");
        try
        {
            if (!File.Exists(_path)) return;
            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), JsonOptions);
            _steamAccount = data?.SteamAccount;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _steamAccount = null;
        }
    }

    public string Path => _path;

    public string? SteamAccount
    {
        get { lock (_gate) return _steamAccount; }
        set
        {
            lock (_gate)
            {
                _steamAccount = string.IsNullOrWhiteSpace(value) ? null : value;
                Save();
            }
        }
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Data(_steamAccount), JsonOptions));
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
