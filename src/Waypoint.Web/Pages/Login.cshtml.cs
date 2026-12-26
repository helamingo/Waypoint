using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

[AllowAnonymous]
public sealed class LoginModel(AdminUserStore users) : PageModel
{
    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? ReturnUrl { get; set; }

    public string? Error { get; private set; }
    public bool HasUsers => users.HasUsers;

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
            Error = "No local administrator exists. Create one on the server machine first.";
            return Page();
        }
        var user = users.Verify(UserName, Password);
        if (user is null)
        {
            await Task.Delay(Random.Shared.Next(250, 500));
            Error = "Incorrect user name or password.";
            return Page();
        }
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
