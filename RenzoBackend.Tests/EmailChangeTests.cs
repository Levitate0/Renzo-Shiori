using RenzoBackend.Controllers;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Review finding 71: changing the reset address needs the current password.</summary>
public class EmailChangeTests
{
    private static Models.Database.UserEntity User(string? email, bool password) => new()
    {
        Username = "u", Email = email, PasswordHash = password ? "h" : null, Salt = password ? "s" : null,
    };

    [Fact]
    public void Only_a_real_change_on_a_password_account_needs_the_password()
    {
        Assert.True(AuthController.EmailChangeNeedsPassword(User("a@x.io", true), "b@x.io"));
        Assert.True(AuthController.EmailChangeNeedsPassword(User("a@x.io", true), ""));       // clearing it too
        Assert.True(AuthController.EmailChangeNeedsPassword(User(null, true), "b@x.io"));
        Assert.False(AuthController.EmailChangeNeedsPassword(User("a@x.io", true), " A@x.io ")); // same address
        Assert.False(AuthController.EmailChangeNeedsPassword(User("a@x.io", true), null));     // left unchanged
        Assert.False(AuthController.EmailChangeNeedsPassword(User("a@x.io", false), "b@x.io")); // no password to prove
    }
}
