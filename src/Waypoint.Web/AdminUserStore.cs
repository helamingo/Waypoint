using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Core;
using Microsoft.AspNetCore.Identity;

namespace Waypoint.Web;

public sealed record StoredUser(string UserName, string PasswordHash, string[] Roles, string SecurityStamp,
    string? TotpSecret = null, string[]? RecoveryCodeHashes = null, bool TotpEnabled = false, long TotpLastStep = -1);
public sealed record UserSummary(string UserName, string[] Roles, bool TwoFactorEnabled);
public sealed record TotpState(bool Enabled, int RecoveryCodes);
public enum PasswordChangeResult { Changed, UserNotFound, WrongPassword }

/// <summary>Local accounts for the web panel, kept beside its own data, never in the checkout.</summary>
public sealed class AdminUserStore
{
    public const string AdminRole = "Admin";
    public const string ViewerRole = "Viewer";
    public static readonly string[] Roles = [AdminRole, ViewerRole];

    readonly string _path;
    readonly PasswordHasher<StoredUser> _hasher = new();
    readonly object _lock = new();
    List<StoredUser> _users = [];

    public string Path => _path;

    public static void ValidateRole(string? role)
    {
        if (role is not (AdminRole or ViewerRole))
            throw new ArgumentException(L.Text("Role must be Admin or Viewer."));
    }

    public IReadOnlyList<UserSummary> List()
    {
        lock (_lock)
            return [.. _users.OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
                .Select(u => new UserSummary(u.UserName, u.Roles, u.TotpEnabled))];
    }

    public AdminUserStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = System.IO.Path.Combine(dataDirectory, "users.json");
        Reload();
    }

    public bool HasUsers
    {
        get { lock (_lock) return _users.Count > 0; }
    }

    void Reload()
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) { _users = []; return; }
            try { _users = JsonSerializer.Deserialize<List<StoredUser>>(File.ReadAllText(_path)) ?? []; }
            catch (Exception e) when (e is IOException or JsonException) { _users = []; }
        }
    }

    void Save()
    {
        lock (_lock)
        {
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_users, new JsonSerializerOptions { WriteIndented = true }));
            if (OperatingSystem.IsLinux())
            {
                try { File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            File.Move(temporary, _path, overwrite: true);
        }
    }

    public void Add(string userName, string password, string role = AdminRole)
    {
        Validate(userName, password);
        ValidateRole(role);
        lock (_lock)
        {
            var user = new StoredUser(userName, "", [role], NewSecurityStamp());
            user = user with { PasswordHash = _hasher.HashPassword(user, password) };
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next.RemoveAll(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            next.Add(user);
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
        }
    }

    public bool SetRole(string userName, string role)
    {
        ValidateRole(role);
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            var user = _users[index];
            if (user.Roles.Length == 1 && user.Roles[0] == role) return true;
            if (user.Roles.Contains(AdminRole) && role != AdminRole
                && _users.Count(u => u.Roles.Contains(AdminRole)) <= 1)
                throw new InvalidOperationException(L.Text("At least one administrator is required."));
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next[index] = user with { Roles = [role], SecurityStamp = NewSecurityStamp() };
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return true;
        }
    }

    /// <summary>Sets a new password for a user after checking the current one. The security stamp changes, so existing
    /// cookies of that user stop being valid.</summary>
    public PasswordChangeResult ChangeOwnPassword(string userName, string? currentPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return PasswordChangeResult.UserNotFound;
            var user = _users[index];
            if (string.IsNullOrEmpty(currentPassword)
                || _hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
                return PasswordChangeResult.WrongPassword;
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next[index] = user with { PasswordHash = _hasher.HashPassword(user, newPassword), SecurityStamp = NewSecurityStamp() };
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return PasswordChangeResult.Changed;
        }
    }

    /// <summary>Sets a new password for another user (administrator reset) without asking for the old one. The security
    /// stamp changes, so that user's existing sessions stop being valid. False when the user does not exist.</summary>
    public bool SetPassword(string userName, string newPassword)
    {
        ValidatePassword(newPassword);
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            var user = _users[index];
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next[index] = user with { PasswordHash = _hasher.HashPassword(user, newPassword), SecurityStamp = NewSecurityStamp() };
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return true;
        }
    }

    public bool EnableTotp(string userName, string secret, IEnumerable<string> recoveryCodes)
    {
        if (!Totp.IsValidSecret(secret))
            throw new ArgumentException(L.Text("Invalid authenticator secret."));
        var codes = recoveryCodes.Select(Totp.NormalizeRecoveryCode).Where(c => c.Length > 0).Distinct().ToArray();
        if (codes.Length == 0)
            throw new ArgumentException(L.Text("At least one recovery code is required."));
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            var user = _users[index];
            var hashes = codes.Select(code => _hasher.HashPassword(user, code)).ToArray();
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next[index] = user with
            {
                TotpSecret = secret,
                RecoveryCodeHashes = hashes,
                TotpEnabled = true,
                TotpLastStep = -1,
            };
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return true;
        }
    }

    public bool DisableTotp(string userName)
    {
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            var previous = _users;
            var next = new List<StoredUser>(_users);
            next[index] = _users[index] with
            {
                TotpSecret = null,
                RecoveryCodeHashes = null,
                TotpEnabled = false,
                TotpLastStep = -1,
            };
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return true;
        }
    }

    public TotpState TotpStatus(string userName)
    {
        lock (_lock)
        {
            var user = _users.FirstOrDefault(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            return user is null ? new(false, 0) : new(user.TotpEnabled, user.RecoveryCodeHashes?.Length ?? 0);
        }
    }

    /// <summary>Checks a TOTP code (newer than the last accepted time step) or a one-time recovery code. Returns the
    /// updated user on success, null otherwise.</summary>
    public StoredUser? VerifySecondFactor(string userName, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        lock (_lock)
        {
            int index = _users.FindIndex(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;
            var user = _users[index];
            if (!user.TotpEnabled || string.IsNullOrEmpty(user.TotpSecret)) return null;
            if (Totp.TryVerify(user.TotpSecret, code, DateTimeOffset.UtcNow, out long matchedStep)
                && matchedStep > user.TotpLastStep)
            {
                var next = new List<StoredUser>(_users);
                next[index] = user with { TotpLastStep = matchedStep };
                _users = next;
                Save();
                return next[index];
            }
            string normalized = Totp.NormalizeRecoveryCode(code);
            var hashes = user.RecoveryCodeHashes ?? [];
            for (int i = 0; i < hashes.Length; i++)
            {
                if (_hasher.VerifyHashedPassword(user, hashes[i], normalized) == PasswordVerificationResult.Failed) continue;
                var remaining = hashes.Where((_, indexFromHash) => indexFromHash != i).ToArray();
                var next = new List<StoredUser>(_users);
                next[index] = user with { RecoveryCodeHashes = remaining.Length > 0 ? remaining : null };
                _users = next;
                Save();
                return next[index];
            }
            return null;
        }
    }

    public bool Remove(string userName)
    {
        lock (_lock)
        {
            var previous = _users;
            var next = new List<StoredUser>(_users);
            if (next.RemoveAll(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase)) == 0) return false;
            _users = next;
            try { Save(); }
            catch { _users = previous; throw; }
            return true;
        }
    }

    public StoredUser? Verify(string? userName, string? password)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password)) return null;
        StoredUser? found;
        lock (_lock) found = _users.FirstOrDefault(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase));
        if (found is null) return null;
        var result = _hasher.VerifyHashedPassword(found, found.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            lock (_lock)
            {
                int index = _users.FindIndex(u => u.UserName.Equals(found.UserName, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) { _users[index] = found with { PasswordHash = _hasher.HashPassword(found, password) }; found = _users[index]; }
            }
            Save();
        }
        return found;
    }

    public bool IsValidSession(string? userName, string? securityStamp)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(securityStamp)) return false;
        lock (_lock)
            return _users.FirstOrDefault(u => u.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase)) is { } user
                && string.Equals(user.SecurityStamp, securityStamp, StringComparison.Ordinal);
    }

    public static void Validate(string userName, string password)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(userName, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{1,63}\z"))
            throw new ArgumentException(L.Text("User name must be 2-64 characters of letters, digits, dot, dash or underscore."));
        ValidatePassword(password);
    }

    public static void ValidatePassword(string password)
    {
        if (password.Length < 12) throw new ArgumentException(L.Text("Password must be at least 12 characters."));
    }

    static string NewSecurityStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
