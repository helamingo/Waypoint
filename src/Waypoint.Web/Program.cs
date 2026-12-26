using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Waypoint.Web;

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

Directory.CreateDirectory(options.DataDirectory);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
builder.WebHost.UseStaticWebAssets();
if (options.IsHttps)
{
    X509Certificate2 certificate = new LocalCertificates(options.DataDirectory).EnsureServerCertificate();
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = certificate));
}
else if (options.AllowInsecureHttp && !options.IsLoopback)
{
    Console.Error.WriteLine("waypoint-web: WARNING: insecure HTTP is reachable from other machines. Put it behind TLS as soon as possible.");
}
builder.WebHost.UseUrls(options.ListenUrl);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(_ => new AdminUserStore(Path.Combine(options.DataDirectory, "auth")));
builder.Services.AddSingleton(_ => new AuditLog(options.DataDirectory));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<WebRuntime>();
builder.Services.AddRazorPages(page => page.Conventions.AllowAnonymousToPage("/Login"));
builder.Services.AddServerSideBlazor();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(cookie =>
{
    cookie.Cookie.Name = "waypoint-web.auth";
    cookie.Cookie.HttpOnly = true;
    cookie.Cookie.SameSite = SameSiteMode.Strict;
    cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    cookie.LoginPath = "/Login";
    cookie.AccessDeniedPath = "/Login";
    cookie.ExpireTimeSpan = TimeSpan.FromHours(8);
    cookie.SlidingExpiration = true;
    cookie.Events.OnValidatePrincipal = async context =>
    {
        // A password change or removed account invalidates existing cookies (security stamp check).
        var store = context.HttpContext.RequestServices.GetRequiredService<AdminUserStore>();
        string? name = context.Principal?.Identity?.Name;
        string? stamp = context.Principal?.FindFirstValue("security_stamp");
        if (name is null || !store.IsValidSession(name, stamp))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    };
});
builder.Services.AddAuthorization(authorization =>
{
    authorization.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});
builder.Services.AddAntiforgery();

var app = builder.Build();
var runtime = app.Services.GetRequiredService<WebRuntime>();

app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
app.Use(async (context, next) =>
{
    // WebSocket/Blazor circuit handshakes bypass CORS in browsers: reject cross-origin hub requests explicitly.
    if (context.Request.Path.StartsWithSegments("/_blazor"))
    {
        string? origin = context.Request.Headers.Origin;
        if (origin is not null && (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            || !string.Equals(originUri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    await next();
});
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    if (context.Request.IsHttps)
        context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();

app.MapGet("/logs/download/{source}", (string source, WebRuntime web) =>
{
    var item = web.Logs.Sources.FirstOrDefault(s => s.Name.Equals(source, StringComparison.OrdinalIgnoreCase) && s.File is not null);
    if (item?.File is null || !File.Exists(item.File)) return Results.NotFound();
    return Results.File(item.File, "text/plain; charset=utf-8", Path.GetFileName(item.File));
});
app.MapRazorPages();
app.MapBlazorHub().RequireAuthorization();
app.MapFallbackToPage("/_Host").RequireAuthorization();

runtime.Logs.Write($"Waypoint Web starting for {options.RepoPath}; listening on {options.ListenUrl}");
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
