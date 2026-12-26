namespace Waypoint.Web;

public sealed record WebOptions(string RepoPath, string DataDirectory, string ListenUrl, bool AllowInsecureHttp, bool ShowHelp = false)
{
    public bool IsHttps => ListenUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    public bool IsLoopback
    {
        get
        {
            if (!Uri.TryCreate(ListenUrl, UriKind.Absolute, out var uri)) return false;
            return uri.Host is "localhost" or "127.0.0.1" or "::1" or "[::1]";
        }
    }

    public static string DefaultDataDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("WAYPOINT_WEB_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(Launcher.Core.Platform.LocalData, "Waypoint-Web");
    }

    public static WebOptions Parse(string[] args)
    {
        string? repo = null, listen = null, data = null;
        bool allowInsecure = false, help = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--repo":
                    repo = Next(args, ref i, "--repo");
                    break;
                case "--listen":
                    listen = Next(args, ref i, "--listen");
                    break;
                case "--data":
                    data = Next(args, ref i, "--data");
                    break;
                case "--allow-insecure-http":
                    allowInsecure = true;
                    break;
                case "-h" or "--help":
                    help = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }
        string dataDirectory = Path.GetFullPath(data ?? DefaultDataDirectory());
        if (help) return new("", dataDirectory, "", false, true);
        repo = repo ?? Environment.GetEnvironmentVariable("WAYPOINT_REPO");
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("A LocalExile folder is required: pass --repo <path> or set WAYPOINT_REPO.");
        repo = Path.GetFullPath(repo);
        if (File.Exists(repo)) throw new ArgumentException($"The LocalExile folder is a file: {repo}");
        bool isCheckout = IsCheckout(repo);
        bool isInstall = Launcher.Core.LocalExileReleases.IsInstall(repo);
        if (!isCheckout && !isInstall && Directory.Exists(repo) && !OnlyWaypointLogs(repo))
            throw new ArgumentException($"The folder is not empty and is not a LocalExile checkout or release install: {repo}");
        listen ??= "http://127.0.0.1:8787";
        if (!Uri.TryCreate(listen, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"--listen must be an http:// or https:// URL, got: {listen}");
        return new(repo, dataDirectory, listen.TrimEnd('/'), allowInsecure);
    }

    public static bool IsCheckout(string folder) =>
        File.Exists(Path.Combine(folder, "GameServer.slnx")) && File.Exists(Path.Combine(folder, "scripts", "dev", "live.ps1"));

    /// <summary>A new folder that only holds the panel's own log from an earlier start (before LocalExile was installed)
    /// is still empty for installation; nothing else may be there.</summary>
    static bool OnlyWaypointLogs(string repo)
    {
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(repo))
            {
                if (!Directory.Exists(entry) || !Path.GetFileName(entry).Equals("logs", StringComparison.OrdinalIgnoreCase)) return false;
                foreach (string file in Directory.EnumerateFileSystemEntries(entry))
                    if (!File.Exists(file) || !Path.GetFileName(file).Equals("waypoint-web.log", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string Next(string[] args, ref int i, string option)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"{option} requires a value.");
        return args[++i];
    }

    public static string HelpText =>
        """
        Waypoint Web - browser control panel for a LocalExile server.

        Usage:
          Waypoint.Web --repo <LocalExile folder> [options]
          Waypoint.Web user add <name> [--data <folder>] [--password-stdin]
          Waypoint.Web cert [--data <folder>]

        Options:
          --repo <folder>         LocalExile checkout or release install to manage. An empty or new folder can be
                                  installed and set up from the web UI (Install & setup page).
          --listen <url>          Listen address (default http://127.0.0.1:8787).
                                  Use https://0.0.0.0:8787 to serve the LAN with the built-in local CA.
          --data <folder>         Web panel data folder (default %LOCALAPPDATA%/Waypoint-Web or ~/.local/share/Waypoint-Web)
          --allow-insecure-http   Explicitly allow plain HTTP on a non-loopback address (not recommended)
        """;
}
