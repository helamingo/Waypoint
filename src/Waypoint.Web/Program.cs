using Waypoint.Web;

if (Launcher.Core.SqliteHelperCli.TryRun(args) is { } helperExit) return helperExit;

var cli = args.FirstOrDefault();
if (cli is "user" or "cert" or "help" or "--help" or "-h")
    return RunCli(args);

WebOptions options;
try
{
    options = WebOptions.Parse(args);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"waypoint-web: {e.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(WebOptions.HelpText);
    return 2;
}
if (options.ShowHelp)
{
    Console.WriteLine(WebOptions.HelpText);
    return 0;
}
if (!options.IsLoopback && !options.IsHttps && !options.AllowInsecureHttp)
{
    Console.Error.WriteLine("waypoint-web: plain HTTP is allowed only on loopback. Use https://<address>:<port> for LAN access, or pass --allow-insecure-http explicitly.");
    return 2;
}

var app = WebHost.Build(options);
var runtime = app.Services.GetRequiredService<WebRuntime>();
if (!app.Services.GetRequiredService<AdminUserStore>().HasUsers)
{
    string code = app.Services.GetRequiredService<FirstRunSetup>().Code;
    Console.WriteLine("waypoint-web: no local administrator exists yet.");
    Console.WriteLine($"waypoint-web: open {options.ListenUrl}/Setup in a browser and enter this one-time first-run setup code: {code}");
    Console.WriteLine("waypoint-web: (or run `Waypoint.Web user add admin` and restart the panel)");
}
_ = Task.Run(async () =>
{
    await Task.Delay(250);
    await runtime.RefreshAsync();
});
app.Run();
return 0;

static int RunCli(string[] args)
{
    string command = args[0];
    if (command is "help" or "--help" or "-h")
    {
        Console.WriteLine(WebOptions.HelpText);
        return 0;
    }
    string data = WebOptions.DefaultDataDirectory();
    var rest = new List<string>();
    for (int i = 1; i < args.Length; i++)
    {
        if (args[i] == "--data" && i + 1 < args.Length) { data = Path.GetFullPath(args[++i]); continue; }
        if (args[i] == "--password-stdin") continue;
        rest.Add(args[i]);
    }
    if (command == "cert")
    {
        Console.WriteLine(new LocalCertificates(data).Describe());
        return 0;
    }
    if (command == "user")
    {
        if (rest.Count != 2 || rest[0] is not ("add" or "remove"))
        {
            Console.Error.WriteLine("Usage: Waypoint.Web user add|remove <name> [--data <folder>] [--password-stdin]");
            return 2;
        }
        string name = rest[1];
        try
        {
            var store = new AdminUserStore(Path.Combine(data, "auth"));
            if (rest[0] == "remove")
            {
                if (!store.Remove(name)) { Console.Error.WriteLine($"User '{name}' was not found."); return 1; }
                Console.WriteLine($"Administrator '{name}' removed from {store.Path}");
                return 0;
            }
            string? password;
            if (args.Contains("--password-stdin"))
            {
                Console.InputEncoding = new System.Text.UTF8Encoding(false);
                password = Console.In.ReadLine();
                if (password is null) { Console.Error.WriteLine("No password on standard input."); return 2; }
            }
            else
            {
                Console.Write("Password (min 12 characters): ");
                password = ReadHidden();
                Console.WriteLine();
                Console.Write("Repeat password: ");
                string? again = ReadHidden();
                Console.WriteLine();
                if (password != again) { Console.Error.WriteLine("Passwords do not match."); return 2; }
            }
            store.Add(name, password);
            Console.WriteLine($"Administrator '{name}' saved in {store.Path}");
            return 0;
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }
    Console.Error.WriteLine(WebOptions.HelpText);
    return 2;
}

static string ReadHidden()
{
    if (Console.IsInputRedirected) return Console.In.ReadLine() ?? "";
    var text = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
    }
    return text.ToString();
}
