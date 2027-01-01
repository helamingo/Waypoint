using Launcher.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

/// <summary>Streams prepared files from the administrator's browser into the panel data folder and imports them for
/// server-only mode, so no separate file transfer tool is needed. Requires a signed-in administrator; the temporary
/// upload folder is removed after the import attempt.</summary>
[Authorize(Roles = AdminUserStore.AdminRole)]
[RequestSizeLimit(600_000_000)]
[RequestFormLimits(MultipartBodyLengthLimit = 600_000_000)]
public sealed class ServerOnlyUploadModel(WebRuntime runtime) : PageModel
{
    static readonly PendingConfirmations Confirmations = new();
    [BindProperty] public IFormFile? GameFilesZip { get; set; }
    [BindProperty] public IFormFile? LoginKeys { get; set; }
    [BindProperty] public IFormFile? GameExe { get; set; }
    [BindProperty] public IFormFile? PatchedExe { get; set; }
    [BindProperty] public string? ConfirmationToken { get; set; }

    public string? Message { get; private set; }
    public bool Ok { get; private set; }
    public bool ReleaseInstalled { get; private set; }

    void NewConfirmation() =>
        ConfirmationToken = Confirmations.Create("serveronly:upload", null, User.Identity?.Name ?? "web");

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

    public void OnGet()
    {
        ReleaseInstalled = runtime.IsRelease;
        if (ReleaseInstalled) NewConfirmation();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellation)
    {
        ReleaseInstalled = runtime.IsRelease;
        string? suppliedToken = ConfirmationToken;
        NewConfirmation();
        if (!ReleaseInstalled)
        {
            Message = L.Text("Server-only mode needs a LocalExile release install first.");
            return Page();
        }
        if (GameFilesZip is null && LoginKeys is null && GameExe is null && PatchedExe is null)
        {
            Message = L.Text("Choose at least one prepared file to upload.");
            return Page();
        }
        string user = User.Identity?.Name ?? "web";
        if (!Confirmations.Consume(suppliedToken, "serveronly:upload", null, user))
        {
            Message = L.Text("The confirmation expired or belongs to another session. Request it again.");
            return Page();
        }
        string folder = Path.Combine(runtime.Options.DataDirectory, "uploads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        RestrictDirectory(folder);
        try
        {
            async Task<string?> SaveAsync(IFormFile? file, string name)
            {
                if (file is null || file.Length == 0) return null;
                string path = Path.Combine(folder, name);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                await file.CopyToAsync(output, cancellation);
                await output.FlushAsync(cancellation);
                RestrictFile(path);
                return path;
            }
            string? gameFiles = await SaveAsync(GameFilesZip, "game-files.zip");
            string? keys = await SaveAsync(LoginKeys, "login-keys.json");
            string? gameExe = await SaveAsync(GameExe, "Game.exe");
            string? patched = await SaveAsync(PatchedExe, "Game.patched.exe");
            var result = await runtime.ImportServerOnlyAsync(new ServerOnlyImportRequest(gameFiles, keys, gameExe, patched), user, cancellation);
            Ok = result?.Ok == true;
            Message = result?.Message ?? L.Text("Another operation is running.");
            if (Ok) return Redirect("/install");
            return Page();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Message = L.Text("The upload failed: {0}", e.Message);
            return Page();
        }
        catch (OperationCanceledException)
        {
            Message = L.Text("The upload was cancelled.");
            return Page();
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
