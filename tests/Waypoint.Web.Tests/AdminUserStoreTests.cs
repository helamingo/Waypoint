using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class AdminUserStoreTests
{
    [Fact]
    public void Add_verify_and_remove_user()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        Assert.False(store.HasUsers);

        store.Add("admin", "correct horse battery");
        Assert.True(store.HasUsers);
        var user = store.Verify("ADMIN", "correct horse battery");
        Assert.NotNull(user);
        Assert.Equal("admin", user!.UserName);
        Assert.Equal(["Admin"], user.Roles);
        Assert.Null(store.Verify("admin", "wrong password"));
        Assert.Null(store.Verify("missing", "correct horse battery"));
        Assert.True(store.IsValidSession("admin", user.SecurityStamp));
        Assert.False(store.IsValidSession("admin", "other stamp"));

        var reloaded = new AdminUserStore(temp.Path);
        Assert.NotNull(reloaded.Verify("admin", "correct horse battery"));

        Assert.True(store.Remove("ADMIN"));
        Assert.False(store.Remove("admin"));
        Assert.False(new AdminUserStore(temp.Path).HasUsers);
    }

    [Fact]
    public void Replacing_a_user_changes_password_and_security_stamp()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        store.Add("admin", "first password 123");
        string oldStamp = store.Verify("admin", "first password 123")!.SecurityStamp;

        store.Add("admin", "second password 456");
        Assert.Null(store.Verify("admin", "first password 123"));
        var user = store.Verify("admin", "second password 456");
        Assert.NotNull(user);
        Assert.NotEqual(oldStamp, user!.SecurityStamp);
        Assert.False(store.IsValidSession("admin", oldStamp));
        Assert.DoesNotContain("second password 456", File.ReadAllText(Path.Combine(temp.Path, "users.json")));
    }

    [Fact]
    public void Roles_are_listed_updated_with_session_invalidation_and_guard_the_last_admin()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        store.Add("admin", "correct horse battery");
        store.Add("viewer", "viewer password 123", AdminUserStore.ViewerRole);
        Assert.Equal(["Viewer"], store.Verify("viewer", "viewer password 123")!.Roles);
        var list = store.List();
        Assert.Equal(["admin", "viewer"], list.Select(u => u.UserName));
        Assert.Equal([false, false], list.Select(u => u.TwoFactorEnabled));
        string oldStamp = store.Verify("viewer", "viewer password 123")!.SecurityStamp;

        Assert.True(store.SetRole("viewer", AdminUserStore.AdminRole));
        var promoted = store.Verify("viewer", "viewer password 123")!;
        Assert.Equal(["Admin"], promoted.Roles);
        Assert.NotEqual(oldStamp, promoted.SecurityStamp);
        Assert.False(store.IsValidSession("viewer", oldStamp));

        Assert.Throws<ArgumentException>(() => store.SetRole("viewer", "Owner"));
        Assert.False(store.SetRole("missing", AdminUserStore.AdminRole));
        Assert.True(store.SetRole("viewer", AdminUserStore.ViewerRole));
        Assert.Throws<InvalidOperationException>(() => store.SetRole("admin", AdminUserStore.ViewerRole));
    }

    [Fact]
    public void Totp_codes_and_recovery_codes_are_one_time_and_disable_clears_them()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        store.Add("admin", "correct horse battery");
        string secret = Totp.GenerateSecret();
        var recovery = Totp.GenerateRecoveryCodes(3);
        Assert.True(store.EnableTotp("admin", secret, recovery));
        Assert.True(store.IsValidSession("admin", store.Verify("admin", "correct horse battery")!.SecurityStamp));
        Assert.Equal(new TotpState(true, 3), store.TotpStatus("admin"));
        Assert.Null(store.VerifySecondFactor("admin", "000000"));

        string code = Totp.Code(secret, DateTimeOffset.UtcNow);
        var accepted = store.VerifySecondFactor("admin", code);
        Assert.NotNull(accepted);
        Assert.True(accepted!.TotpEnabled);
        Assert.Null(store.VerifySecondFactor("admin", code));

        var next = store.VerifySecondFactor("admin", Totp.Code(secret, DateTimeOffset.UtcNow.AddSeconds(30)));
        Assert.NotNull(next);

        var recovered = store.VerifySecondFactor("admin", recovery[0]);
        Assert.NotNull(recovered);
        Assert.Equal(new TotpState(true, 2), store.TotpStatus("admin"));
        Assert.Null(store.VerifySecondFactor("admin", recovery[0]));

        Assert.True(store.DisableTotp("admin"));
        Assert.Equal(new TotpState(false, 0), store.TotpStatus("admin"));
        Assert.Null(store.VerifySecondFactor("admin", Totp.Code(secret, DateTimeOffset.UtcNow.AddSeconds(60))));
        var reloaded = new AdminUserStore(temp.Path).Verify("admin", "correct horse battery")!;
        Assert.False(reloaded.TotpEnabled);
        Assert.Null(reloaded.TotpSecret);
    }

    [Fact]
    public void Changing_own_password_checks_the_current_password_and_bumps_the_security_stamp()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        store.Add("admin", "first password 123");
        string oldStamp = store.Verify("admin", "first password 123")!.SecurityStamp;

        Assert.Equal(PasswordChangeResult.WrongPassword, store.ChangeOwnPassword("admin", "", "second password 456"));
        Assert.Equal(PasswordChangeResult.WrongPassword, store.ChangeOwnPassword("admin", "wrong password", "second password 456"));
        Assert.Equal(PasswordChangeResult.UserNotFound, store.ChangeOwnPassword("missing", "first password 123", "second password 456"));
        Assert.Throws<ArgumentException>(() => store.ChangeOwnPassword("admin", "first password 123", "short"));
        Assert.NotNull(store.Verify("admin", "first password 123"));

        Assert.Equal(PasswordChangeResult.Changed, store.ChangeOwnPassword("admin", "first password 123", "second password 456"));
        Assert.Null(store.Verify("admin", "first password 123"));
        var changed = store.Verify("admin", "second password 456");
        Assert.NotNull(changed);
        Assert.NotEqual(oldStamp, changed!.SecurityStamp);
        Assert.False(store.IsValidSession("admin", oldStamp));
        Assert.True(store.IsValidSession("admin", changed.SecurityStamp));
        Assert.DoesNotContain("second password 456", File.ReadAllText(Path.Combine(temp.Path, "users.json")));

        var reloaded = new AdminUserStore(temp.Path);
        Assert.NotNull(reloaded.Verify("admin", "second password 456"));
        Assert.Equal(PasswordChangeResult.Changed, reloaded.ChangeOwnPassword("ADMIN", "second password 456", "third password 789"));
    }

    [Fact]
    public void Administrator_password_reset_sets_a_new_password_and_invalidates_existing_sessions()
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        store.Add("admin", "correct horse battery");
        store.Add("viewer", "viewer password 123", AdminUserStore.ViewerRole);
        string oldStamp = store.Verify("viewer", "viewer password 123")!.SecurityStamp;

        Assert.Throws<ArgumentException>(() => store.SetPassword("viewer", "short"));
        Assert.False(store.SetPassword("missing", "new viewer password 456"));
        Assert.NotNull(store.Verify("viewer", "viewer password 123"));

        Assert.True(store.SetPassword("VIEWER", "new viewer password 456"));
        Assert.Null(store.Verify("viewer", "viewer password 123"));
        var reset = store.Verify("viewer", "new viewer password 456");
        Assert.NotNull(reset);
        Assert.Equal(["Viewer"], reset!.Roles);
        Assert.NotEqual(oldStamp, reset.SecurityStamp);
        Assert.False(store.IsValidSession("viewer", oldStamp));
        Assert.NotNull(store.Verify("admin", "correct horse battery"));
        Assert.DoesNotContain("new viewer password 456", File.ReadAllText(Path.Combine(temp.Path, "users.json")));
    }

    [Theory]
    [InlineData("x", "123456789012")]
    [InlineData("bad name", "123456789012")]
    [InlineData("admin", "short")]
    [InlineData("admin", "12345678901")]
    public void Add_rejects_invalid_name_or_short_password(string name, string password)
    {
        using var temp = new TempDirectory();
        var store = new AdminUserStore(temp.Path);
        Assert.Throws<ArgumentException>(() => store.Add(name, password));
        Assert.False(store.HasUsers);
    }
}
