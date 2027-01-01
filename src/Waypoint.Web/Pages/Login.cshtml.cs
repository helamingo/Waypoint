using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace Waypoint.Web.Pages;

[AllowAnonymous]
public sealed class LoginModel : PageModel
{
    readonly AdminUserStore users;
    readonly LoginThrottle throttle;
    readonly AuditLog audit;
    readonly IDataProtector challengeProtector;

    public LoginModel(AdminUserStore users, LoginThrottle throttle, AuditLog audit, IDataProtectionProvider protection)
    {
        this.users = users;
        this.throttle = throttle;
        this.audit = audit;
        challengeProtector = protection.CreateProtector("Waypoint.Web.TwoFactorChallenge");
    }

    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? ReturnUrl { get; set; }
    [BindProperty] public string? ChallengeToken { get; set; }
    [BindProperty] public string? Code { get; set; }

    public string? Error { get; private set; }
    public bool HasUsers => users.HasUsers;
    public bool NeedsTwoFactor { get; private set; }
    public bool PasswordChanged => Request.Query["changed"] == "1";

    string RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public IActionResult OnGet(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            string target = SafeReturn(returnUrl);
            if (target == "/" && !User.IsInRole(AdminUserStore.AdminRole)) target = "/performance";
            return Redirect(target);
        }
        ReturnUrl = SafeReturn(returnUrl);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        ReturnUrl = SafeReturn(ReturnUrl);
        if (!string.IsNullOrWhiteSpace(ChallengeToken)) return await OnPostTwoFactorAsync();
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
        if (user.TotpEnabled)
        {
            audit.Write(user.UserName, RemoteIp, "login", "challenge", "two-factor required");
            ChallengeToken = ProtectChallenge(user.UserName, ReturnUrl!, DateTimeOffset.UtcNow.AddMinutes(5));
            NeedsTwoFactor = true;
            return Page();
        }
        throttle.Succeed(key);
        return await CompleteSignInAsync(user, ReturnUrl!);
    }

    async Task<IActionResult> OnPostTwoFactorAsync()
    {
        NeedsTwoFactor = true;
        if (!TryReadChallenge(ChallengeToken, out string userName, out string returnUrl, out string? failure))
        {
            NeedsTwoFactor = false;
            ChallengeToken = null;
            audit.Write(UserName ?? "", RemoteIp, "login", "failed", "invalid or expired two-factor challenge");
            Error = failure ?? L.Text("The sign-in challenge expired. Enter your user name and password again.");
            return Page();
        }
        string key = LoginThrottle.Key(RemoteIp, null);
        if (throttle.LockedFor(key) is { } locked)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(locked.TotalSeconds));
            audit.Write(userName, RemoteIp, "login", "locked", "too many failed attempts");
            Error = L.Text("Too many failed attempts. Try again in {0} seconds.", seconds);
            return Page();
        }
        var user = users.VerifySecondFactor(userName, Code);
        if (user is null)
        {
            throttle.Fail(key);
            audit.Write(userName, RemoteIp, "login", "failed", "incorrect two-factor code");
            await Task.Delay(Random.Shared.Next(250, 500));
            Error = L.Text("Incorrect two-factor code.");
            return Page();
        }
        throttle.Succeed(key);
        ReturnUrl = returnUrl;
        return await CompleteSignInAsync(user, returnUrl);
    }

    string ProtectChallenge(string userName, string returnUrl, DateTimeOffset expires)
    {
        string payload = $"{userName}\n{SafeReturn(returnUrl)}\n{expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";
        return WebEncoders.Base64UrlEncode(challengeProtector.Protect(Encoding.UTF8.GetBytes(payload)));
    }

    bool TryReadChallenge(string? token, out string userName, out string returnUrl, out string? failure)
    {
        userName = "";
        returnUrl = "/";
        failure = null;
        try
        {
            string payload = Encoding.UTF8.GetString(challengeProtector.Unprotect(WebEncoders.Base64UrlDecode(token ?? "")));
            string[] parts = payload.Split('\n');
            if (parts.Length != 3 || parts[0].Length == 0
                || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long expires)
                || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expires)
            {
                failure = L.Text("The sign-in challenge expired. Enter your user name and password again.");
                return false;
            }
            userName = parts[0];
            returnUrl = SafeReturn(parts[1]);
            return true;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            failure = L.Text("The sign-in challenge expired. Enter your user name and password again.");
            return false;
        }
    }

    async Task<IActionResult> CompleteSignInAsync(StoredUser user, string returnUrl)
    {
        audit.Write(user.UserName, RemoteIp, "login", "ok", user.TotpEnabled ? "two-factor" : null);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserName),
            new(ClaimTypes.Name, user.UserName),
            new("security_stamp", user.SecurityStamp),
        };
        foreach (string role in user.Roles.Where(AdminUserStore.Roles.Contains).Distinct(StringComparer.Ordinal))
            claims.Add(new(ClaimTypes.Role, role));
        if (!claims.Any(c => c.Type == ClaimTypes.Role)) claims.Add(new(ClaimTypes.Role, AdminUserStore.ViewerRole));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { IsPersistent = false });
        string target = SafeReturn(returnUrl);
        if (target == "/" && !user.Roles.Contains(AdminUserStore.AdminRole)) target = "/performance";
        return LocalRedirect(target);
    }

    static string SafeReturn(string? value) => !string.IsNullOrEmpty(value) && value.StartsWith('/') && !value.StartsWith("//") && !value.StartsWith("/\\")
        ? value : "/";
}
