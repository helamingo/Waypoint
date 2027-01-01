using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

namespace Waypoint.Web;

public enum Severity { Info, Warning, Error }

public sealed record LogLine(string Source, string Text, Severity Severity, DateTime At)
{
    /// <summary>Monotonic position in the hub's stream; lets a browser hide everything up to a point without timestamps.</summary>
    public long Sequence { get; internal set; }
}

/// <summary>Follows one log file and returns the lines appended since the last read.</summary>
sealed class LogTail(string path, long initialBytes = 512 * 1024)
{
    public string Path { get; } = path;
    public long InitialBytes { get; } = initialBytes;

    long _position = -1;
    Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    readonly StringBuilder _partial = new();

    public bool Restarted { get; private set; }

    public List<string> Read()
    {
        Restarted = false;
        var lines = new List<string>();
        if (!File.Exists(Path))
        {
            if (_position > 0) Reset();
            return lines;
        }
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            if (_position < 0 || length < _position)
            {
                if (_position >= 0) Reset();
                _position = Math.Max(0, length - InitialBytes);
                if (_position > 0) _partial.Append('\0');
            }
            if (length == _position) return lines;
            stream.Position = _position;
            var bytes = new byte[Math.Min(length - _position, 4 * 1024 * 1024)];
            int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            _position += read;
            var chars = new char[_decoder.GetCharCount(bytes, 0, read)];
            _decoder.GetChars(bytes, 0, read, chars, 0);
            foreach (char c in chars)
            {
                if (c == '\n')
                {
                    string line = _partial.ToString().TrimEnd('\r');
                    _partial.Clear();
                    if (!line.StartsWith('\0')) lines.Add(line);
                }
                else _partial.Append(c);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return lines;
    }

    void Reset()
    {
        Restarted = true;
        _position = -1;
        _partial.Clear();
        _decoder = new UTF8Encoding(false).GetDecoder();
    }
}

static partial class LogSeverity
{
    public static Severity Of(string line, bool errorFile = false)
    {
        if (errorFile && line.Trim().Length > 0) return Severity.Error;
        if (ErrorWords().IsMatch(line)) return Severity.Error;
        if (WarningWords().IsMatch(line)) return Severity.Warning;
        return Severity.Info;
    }

    [GeneratedRegex(@"\b(?:exception|failed|failure|fatal|unhandled|crash(?:ed)?)\b|(?<!\b0 )\berrors?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorWords();

    [GeneratedRegex(@"\b(warning|warn|slow|took \d+ ms|over \d+ ms)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WarningWords();
}

/// <summary>Pure text and severity filtering for the Logs page.</summary>
public static class WebLogQuery
{
    public static List<LogLine> Filter(IEnumerable<LogLine> lines, string? search, string? level)
    {
        string[] tokens = (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string mode = (level ?? "all").Trim().ToLowerInvariant();
        var result = new List<LogLine>();
        foreach (var line in lines)
        {
            if (!SeverityMatches(line.Severity, mode)) continue;
            if (tokens.Length > 0 && !tokens.All(token => line.Text.Contains(token, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(line);
        }
        return result;
    }

    public static bool SeverityMatches(Severity severity, string? level) =>
        (level ?? "all").Trim().ToLowerInvariant() switch
        {
            "error" => severity == Severity.Error,
            "warn" or "warning" => severity is Severity.Error or Severity.Warning,
            _ => true,
        };
}

public sealed class LogSource(string name, string? log, string? err = null) : INotifyPropertyChanged
{
    public const int MaxLines = 5000;
    public string Name { get; } = name;
    public string? File { get; } = log;
    internal LogTail? Log { get; } = log is null ? null : new LogTail(log);
    internal LogTail? Err { get; } = err is null ? null : new LogTail(err);
    public List<LogLine> Lines { get; } = [];
    public int Errors { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public void DisplayChanged() => PropertyChanged?.Invoke(this, new(nameof(Errors)));
}

/// <summary>Follows every log twice a second and keeps the newest lines of each source.</summary>
public sealed class WebLogHub : IDisposable
{
    public LogSource Launcher { get; } = new("Launcher", null);
    public LogSource AllErrors { get; } = new("All errors", null);
    public IReadOnlyList<LogSource> Sources { get; }

    public event Action<LogSource, IReadOnlyList<LogLine>, bool>? Appended;
    /// <summary>Raised after a source or every source is cleared in the shared in-memory hub so open pages refresh.</summary>
    public event Action? Cleared;

    readonly Timer _timer;
    readonly Lock _lock = new();
    int _busy;
    long _sequence;

    /// <summary>The newest sequence assigned to a log line; pass this to ClearView filtering.</summary>
    public long Sequence
    {
        get { lock (_lock) return _sequence; }
    }

    public WebLogHub(string repoPath, string dataDirectory)
    {
        string logs = Path.Combine(repoPath, "logs");
        string Logs(string file) => Path.Combine(logs, file);
        Sources =
        [
            AllErrors,
            new("Gateway", Logs("live-gateway.log"), Logs("live-gateway.err")),
            new("Auth", Logs("live-auth.log"), Logs("live-auth.err")),
            new("Patch", Logs("live-patch.log"), Logs("live-patch.err")),
            new("Walk maps", Logs("walkmaps.log"), Logs("walkmaps.err")),
            new("Dev host", Logs("launcher-host.log"), Logs("launcher-host.err")),
            new("Client", Path.Combine(repoPath, "Client", "logs", "Client.txt")),
            Launcher,
        ];
        _timer = new Timer(_ => Poll(), null, 0, 500);
    }

    public void Write(string text, Severity? severity = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = new LogLine(Launcher.Name, text, severity ?? LogSeverity.Of(text), DateTime.Now);
        lock (_lock) Add(Launcher, [line], false);
        try
        {
            string logs = Path.Combine(Environment.CurrentDirectory, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "waypoint-web.log"), $"{line.At:yyyy-MM-dd HH:mm:ss} [{line.Severity}] {line.Text}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            foreach (var source in Sources)
            {
                var lines = new List<LogLine>();
                bool restarted = false;
                foreach (var (tail, isErr) in new[] { (source.Log, false), (source.Err, true) })
                {
                    if (tail is null) continue;
                    var read = tail.Read();
                    restarted |= tail.Restarted && !isErr;
                    var now = DateTime.Now;
                    lines.AddRange(read.Select(l => new LogLine(source.Name, isErr ? $"[stderr] {l}" : l, LogSeverity.Of(l, isErr), now)));
                }
                if (lines.Count > 0 || restarted)
                    lock (_lock) Add(source, lines, restarted);
            }
        }
        catch (Exception e) { Write($"reading the logs failed: {e.Message}", Severity.Error); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    void Add(LogSource source, List<LogLine> lines, bool restarted)
    {
        foreach (var line in lines)
            if (line.Sequence == 0) line.Sequence = ++_sequence;
        if (restarted) { source.Lines.Clear(); source.Errors = 0; }
        source.Lines.AddRange(lines);
        if (source.Lines.Count > LogSource.MaxLines) source.Lines.RemoveRange(0, source.Lines.Count - LogSource.MaxLines);
        var errors = lines.Where(l => l.Severity == Severity.Error).ToList();
        source.Errors += errors.Count;
        Appended?.Invoke(source, lines, restarted);
        if (errors.Count > 0 && source != AllErrors)
        {
            AllErrors.Lines.AddRange(errors);
            AllErrors.Errors += errors.Count;
            if (AllErrors.Lines.Count > LogSource.MaxLines) AllErrors.Lines.RemoveRange(0, AllErrors.Lines.Count - LogSource.MaxLines);
            Appended?.Invoke(AllErrors, errors, false);
        }
    }

    public List<LogLine> Snapshot(LogSource source)
    {
        lock (_lock) return [.. source.Lines];
    }

    public void Clear(LogSource source)
    {
        lock (_lock) { source.Lines.Clear(); source.Errors = 0; }
        Cleared?.Invoke();
    }

    public bool HasAnyLines()
    {
        lock (_lock) return Sources.Any(s => s.Lines.Count > 0 || s.Errors > 0);
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            foreach (var source in Sources)
            {
                source.Lines.Clear();
                source.Errors = 0;
            }
        }
        Cleared?.Invoke();
    }

    public void Dispose() => _timer.Dispose();
}
