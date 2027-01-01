using Launcher.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Waypoint.Web.Pages;

/// <summary>Uploads a portable backup archive (backup.json plus saves.db or characters.db/auth.db) and adds it to
/// the current installation's backup history after validating metadata and SQLite integrity.</summary>
[Authorize(Roles = AdminUserStore.AdminRole)]
[RequestSizeLimit(110_000_000)]
[RequestFormLimits(MultipartBodyLengthLimit = 110_000_000)]
public sealed class BackupUploadModel(WebRuntime runtime) : PageModel
{
    static readonly PendingConfirmations Confirmations = new();
    [BindProperty] public IFormFile? Archive { get; set; }
    [BindProperty] public string? ConfirmationToken { get; set; }

    public string? Message { get; private set; }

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

    void NewConfirmation() =>
        ConfirmationToken = Confirmations.Create("backups:upload", null, User.Identity?.Name ?? "web");

    public void OnGet() => NewConfirmation();

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellation)
    {
        string? supplied = ConfirmationToken;
        NewConfirmation();
        if (Archive is null || Archive.Length == 0)
        {
            Message = L.Text("Choose a backup archive.");
            return Page();
        }
        if (Archive.Length > WebBackupArchive.MaxArchiveBytes)
        {
            Message = L.Text("The backup archive is larger than 100 MB.");
            return Page();
        }
        string user = User.Identity?.Name ?? "web";
        if (!Confirmations.Consume(supplied, "backups:upload", null, user))
        {
            Message = L.Text("The confirmation expired or belongs to another session. Request it again.");
            return Page();
        }
        string work = Path.Combine(runtime.Options.DataDirectory, "uploads", Guid.NewGuid().ToString("N"));
        string? archivePath = null;
        try
        {
            Directory.CreateDirectory(work);
            RestrictDirectory(work);
            archivePath = Path.Combine(work, "backup.zip");
            await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await Archive.CopyToAsync(output, cancellation);
                await output.FlushAsync(cancellation);
            }
            RestrictFile(archivePath);
            var result = await runtime.UploadBackupArchiveAsync(archivePath, user, cancellation);
            if (result.Ok && result.BackupId is { Length: > 0 } id)
                return Redirect("/backups?uploaded=" + Uri.EscapeDataString(id));
            Message = result.Message;
            return Page();
        }
        catch (OperationCanceledException)
        {
            Message = L.Text("The upload was cancelled.");
            return Page();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException
            or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            Message = e.Message;
            return Page();
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
