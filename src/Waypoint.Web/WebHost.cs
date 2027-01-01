using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

namespace Waypoint.Web;

/// <summary>Builds the ASP.NET Core host for a parsed <see cref="WebOptions"/>. Kept separate from the CLI entry
/// point so integration tests can start the same middleware, authentication and endpoints on an ephemeral port.</summary>
public static class WebHost
{
    public static WebApplication Build(WebOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(WebHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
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
        builder.Services.AddSingleton<FirstRunSetup>();
        builder.Services.AddSingleton(_ => new AuditLog(options.DataDirectory));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<LoginThrottle>();
        // One per Blazor circuit: confirmation tokens are only valid in the session that requested them.
        builder.Services.AddScoped<PendingConfirmations>();
        builder.Services.AddSingleton<WebRuntime>();
        builder.Services.AddHostedService<AutoBackupService>();
        builder.Services.AddDataProtection()
            .SetApplicationName("Waypoint.Web")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDirectory, "dataprotection")));
        builder.Services.AddRazorPages(page => page.Conventions.AllowAnonymousToPage("/Login").AllowAnonymousToPage("/Setup"));
        builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 600_000_000);
        builder.Services.AddServerSideBlazor()
            // Pasted loot-filter text and other admin forms can be several megabytes; default is 32 KB.
            .AddHubOptions(options => options.MaximumReceiveMessageSize = 9 * 1024 * 1024);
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
            authorization.AddPolicy("Admin", policy => policy.RequireRole(AdminUserStore.AdminRole));
        });
        builder.Services.AddAntiforgery();

        var app = builder.Build();
        var runtime = app.Services.GetRequiredService<WebRuntime>();

        app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
        app.Use(async (context, next) =>
        {
            using var auditClient = AuditClientContext.Use(context.Connection.RemoteIpAddress?.ToString());
            await next();
        });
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
                "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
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

        app.MapGet("/backups/download/{id}", (string id, HttpContext context, WebRuntime web) =>
        {
            string user = context.User.Identity?.Name ?? "web";
            var archive = web.PrepareBackupDownload(id, user);
            if (!archive.Ok || archive.Path is null)
                return Results.Text(archive.Message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
            string path = archive.Path;
            context.Response.OnCompleted(() =>
            {
                WebRuntime.DeleteDownloadedFile(path);
                return Task.CompletedTask;
            });
            return Results.File(path, "application/zip", archive.FileName ?? "localexile-backup.zip");
        }).RequireAuthorization("Admin");
        app.MapGet("/audit/export", (HttpContext context, AuditLog audit, string? format, string? q, string? result, string? from, string? to) =>
        {
            string fmt = (format ?? "csv").Trim().ToLowerInvariant();
            if (fmt is not ("csv" or "jsonl"))
                return Results.Text("Unsupported audit export format.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            DateTime? fromDate = ParseAuditDate(from, out bool fromOk), toDate = ParseAuditDate(to, out bool toOk);
            if (!fromOk || !toOk)
                return Results.Text("Invalid audit export date.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            var entries = WebAuditExport.Filter(audit.ReadAll(), q, result, fromDate, toDate);
            string user = context.User.Identity?.Name ?? "web";
            audit.Write(user, null, "audit:export", "ok", $"{fmt}, {entries.Count} entries");
            byte[] bytes = fmt == "csv" ? WebAuditExport.Csv(entries) : WebAuditExport.JsonLines(entries);
            string name = $"waypoint-audit-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{(fmt == "csv" ? "csv" : "jsonl")}";
            return Results.File(bytes, fmt == "csv" ? "text/csv; charset=utf-8" : "application/x-ndjson; charset=utf-8", name);
        }).RequireAuthorization("Admin");
        app.MapGet("/lootfilter/download", (HttpContext context, WebRuntime web, string? name) =>
        {
            string? path = web.LootFilterDownloadPath(name);
            if (path is null) return Results.NotFound();
            string user = context.User.Identity?.Name ?? "web";
            web.Audit.Write(user, null, "lootfilter:download", "ok", Path.GetFileName(path));
            return Results.File(path, "text/plain; charset=utf-8", Path.GetFileName(path));
        }).RequireAuthorization("Admin");
        app.MapGet("/lootfilter/sound-file", (WebRuntime web, string? name) =>
        {
            string? path = web.LootFilterCustomSoundPath(name);
            if (path is null) return Results.NotFound();
            string contentType = Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "audio/mpeg" : "audio/wav";
            return Results.File(path, contentType, Path.GetFileName(path));
        }).RequireAuthorization("Admin");
        app.MapGet("/lootfilter/sound", async (WebRuntime web, string? id) =>
        {
            try
            {
                string? path = await web.LootFilterSoundPathAsync(id);
                if (path is null || !File.Exists(path)) return Results.NotFound();
                return Results.File(path, "audio/wav");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                or HttpRequestException or TaskCanceledException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                return Results.Text(e.Message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            }
        }).RequireAuthorization("Admin");
        app.MapGet("/logs/download/{source}", (string source, WebRuntime web) =>
        {
            var item = web.Logs.Sources.FirstOrDefault(s => s.Name.Equals(source, StringComparison.OrdinalIgnoreCase) && s.File is not null);
            if (item?.File is null || !File.Exists(item.File)) return Results.NotFound();
            return Results.File(item.File, "text/plain; charset=utf-8", Path.GetFileName(item.File));
        }).RequireAuthorization("Admin");
        app.MapGet("/connect/player-pack.zip", async (HttpContext context, WebRuntime web) =>
        {
            string user = context.User.Identity?.Name ?? "web";
            var pack = await web.BuildPlayerPackAsync(user, context.RequestAborted);
            if (!pack.Ok || pack.FilePath is null)
                return Results.Text(pack.Message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            string file = pack.FilePath;
            context.Response.OnCompleted(() =>
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return Task.CompletedTask;
            });
            return Results.File(file, "application/zip", pack.FileName ?? "localexile-player-pack.zip");
        }).RequireAuthorization("Admin");
        app.MapGet("/connect/client-pack.zip", async (HttpContext context, WebRuntime web) =>
        {
            string user = context.User.Identity?.Name ?? "web";
            var pack = await web.BuildFullClientPackAsync(user, context.RequestAborted);
            if (!pack.Ok || pack.FilePath is null)
                return Results.Text(pack.Message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            string file = pack.FilePath;
            context.Response.OnCompleted(() =>
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return Task.CompletedTask;
            });
            return Results.File(file, "application/zip", pack.FileName ?? "localexile-client-pack.zip");
        }).RequireAuthorization("Admin");
        app.MapRazorPages();
        app.MapBlazorHub().RequireAuthorization();
        app.MapFallbackToPage("/_Host").RequireAuthorization();

        runtime.Logs.Write($"Waypoint Web starting for {options.RepoPath}; listening on {options.ListenUrl}");
        return app;
    }

    static DateTime? ParseAuditDate(string? value, out bool valid)
    {
        valid = true;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        valid = false;
        return null;
    }
}
