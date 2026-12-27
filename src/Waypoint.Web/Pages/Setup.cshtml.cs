using Launcher.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

/// <summary>Creates the first local administrator in the browser when the panel has none, using the one-time code
/// printed to the panel's console. Once any administrator exists, /Setup only redirects to /Login.</summary>
[AllowAnonymous]
public sealed class SetupModel(AdminUserStore users, FirstRunSetup setup, LoginThrottle throttle, AuditLog audit) : PageModel
{
    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? RepeatPassword { get; set; }
    [BindProperty] public string? SetupCode { get; set; }

    public string? Error { get; private set; }

    string RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public IActionResult OnGet() => users.HasUsers || setup.Claimed ? Redirect("/Login") : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (users.HasUsers || setup.Claimed) return Redirect("/Login");
        string ip = RemoteIp;
        string key = "setup:" + ip;
        if (throttle.LockedFor(key) is { } locked)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(locked.TotalSeconds));
            audit.Write(UserName ?? "", ip, "setup", "locked", "too many wrong first-run codes");
            Error = L.Text("Too many attempts. Try again in {0} seconds.", seconds);
            return Page();
        }
        string name = (UserName ?? "").Trim();
        string password = Password ?? "";
        try { AdminUserStore.Validate(name, password); }
        catch (ArgumentException e)
        {
            Error = e.Message;
            return Page();
        }
        if (password != (RepeatPassword ?? ""))
        {
            Error = L.Text("The passwords do not match.");
            return Page();
        }
        if (!setup.Matches(SetupCode))
        {
            throttle.Fail(key);
            audit.Write(name, ip, "setup", "failed", "wrong first-run code");
            await Task.Delay(400);
            Error = L.Text("The setup code is not correct. Copy the one-time code shown in the panel's console output.");
            return Page();
        }
        if (!setup.TryClaim())
        {
            Error = L.Text("First-run setup has already been completed.");
            return Page();
        }
        try
        {
            users.Add(name, password);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            setup.ReleaseClaim();
            audit.Write(name, ip, "setup", "failed", e.Message);
            Error = L.Text("The administrator could not be saved. Check the panel data folder permissions and try again.");
            return Page();
        }
        throttle.Succeed(key);
        audit.Write(name, ip, "setup", "ok", "first administrator created");
        return Redirect("/Login");
    }
}
