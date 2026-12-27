using System.Security.Claims;
using Launcher.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

[AllowAnonymous]
public sealed class LoginModel(AdminUserStore users, LoginThrottle throttle, AuditLog audit) : PageModel
{
    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? ReturnUrl { get; set; }

    public string? Error { get; private set; }
    public bool HasUsers => users.HasUsers;

    string RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public IActionResult OnGet(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true) return Redirect(SafeReturn(returnUrl));
        ReturnUrl = SafeReturn(returnUrl);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        ReturnUrl = SafeReturn(ReturnUrl);
        if (!users.HasUsers)
        {
            Error = L.Text("No local administrator exists. Create the first one with first-run setup, or on the server machine first.");
            return Page();
        }
        // Keyed by address only: changing the user name must not dodge a lockout or create a fresh state per guess.
        string key = LoginThrottle.Key(RemoteIp, null);
        if (throttle.LockedFor(key) is { } locked)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(locked.TotalSeconds));
            audit.Write(UserName ?? "", RemoteIp, "login", "locked", "too many failed attempts");
            Error = L.Text("Too many failed attempts. Try again in {0} seconds.", seconds);
            return Page();
        }
        var user = users.Verify(UserName, Password);
        if (user is null)
        {
            throttle.Fail(key);
            audit.Write(UserName ?? "", RemoteIp, "login", "failed", "incorrect user name or password");
            await Task.Delay(Random.Shared.Next(250, 500));
            Error = L.Text("Incorrect user name or password.");
            return Page();
        }
        throttle.Succeed(key);
        audit.Write(user.UserName, RemoteIp, "login", "ok");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserName),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.Role, "Admin"),
            new("security_stamp", user.SecurityStamp),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { IsPersistent = false });
        return LocalRedirect(ReturnUrl!);
    }

    static string SafeReturn(string? value) => !string.IsNullOrEmpty(value) && value.StartsWith('/') && !value.StartsWith("//") && !value.StartsWith("/\\")
        ? value : "/";
}
