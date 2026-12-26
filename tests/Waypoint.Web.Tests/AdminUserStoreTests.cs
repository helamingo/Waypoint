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
