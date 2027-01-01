using Launcher.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

/// <summary>Uploads a mod archive (or takes a server folder path) and installs it as a fresh local mod. The upload
/// requires a one-time server-side confirmation; the temporary archive/folder is deleted after the attempt.</summary>
[Authorize(Roles = AdminUserStore.AdminRole)]
[RequestFormLimits(MultipartBodyLengthLimit = 70_000_000)]
[RequestSizeLimit(70_000_000)]
public sealed class ModUploadModel(WebRuntime runtime) : PageModel
{
    static readonly PendingConfirmations Confirmations = new();
    [BindProperty] public IFormFile? ModZip { get; set; }
    [BindProperty] public string? FolderPath { get; set; }
    [BindProperty] public string? ConfirmationToken { get; set; }

    public string? Message { get; private set; }
    public bool Ok { get; private set; }

    string NewConfirmation() => ConfirmationToken = Confirmations.Create("mod:local-install", null, User.Identity?.Name ?? "web");

    static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { System.IO.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { System.IO.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void OnGet() => NewConfirmation();

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellation)
    {
        string? supplied = ConfirmationToken;
        NewConfirmation();
        bool hasZip = ModZip is { Length: > 0 };
        bool hasFolder = !string.IsNullOrWhiteSpace(FolderPath);
        if (!hasZip && !hasFolder)
        {
            Message = L.Text("Choose a mod archive or enter a server folder path.");
            return Page();
        }
        if (hasZip && hasFolder)
        {
            Message = L.Text("Choose either a mod archive or a server folder, not both.");
            return Page();
        }
        string user = User.Identity?.Name ?? "web";
        if (!Confirmations.Consume(supplied, "mod:local-install", null, user))
        {
            Message = L.Text("The confirmation expired or belongs to another session. Request it again.");
            return Page();
        }
        string? temp = null;
        try
        {
            WebOperationResult? result;
            if (hasZip)
            {
                if (ModZip!.Length > WebModArchive.MaxBytes)
                {
                    Message = L.Text("The uploaded mod archive is larger than 64 MB.");
                    return Page();
                }
                string work = Path.Combine(runtime.Options.DataDirectory, "uploads", Guid.NewGuid().ToString("N"));
                temp = work;
                Directory.CreateDirectory(work);
                RestrictDirectory(work);
                string zip = Path.Combine(work, "mod.zip");
                await using (var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
                {
                    await ModZip.CopyToAsync(output, cancellation);
                    await output.FlushAsync(cancellation);
                }
                RestrictFile(zip);
                result = await runtime.InstallUploadedModZipAsync(zip, user, cancellation);
            }
            else
            {
                result = await runtime.InstallServerFolderModAsync(FolderPath!.Trim(), user, cancellation);
            }
            Ok = result?.Ok == true;
            Message = result?.Message ?? L.Text("Another operation is already running.");
            if (Ok) return Redirect("/mods");
            return Page();
        }
        catch (OperationCanceledException)
        {
            Message = L.Text("The upload was cancelled.");
            return Page();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Message = L.Text("The upload failed: {0}", e.Message);
            return Page();
        }
        finally
        {
            if (temp is not null)
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
