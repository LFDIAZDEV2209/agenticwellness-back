using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Services;

namespace CoppAddresd.UnitTests.Auth.Services;

public sealed class EmailPasswordResetEligibilityTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void HasRecoverableEmail_RequiresConfirmationOnlyWhenPasswordExists(
        bool confirmed, bool hasPassword, bool expected)
    {
        var user = new ApplicationUser
        {
            Email = "patient@example.test",
            EmailConfirmed = confirmed,
            PasswordHash = hasPassword ? "synthetic-hash" : null,
        };

        Assert.Equal(expected, EmailPasswordResetService.HasRecoverableEmail(user));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void HasRecoverableEmail_RejectsAccountsWithoutAnAddress(string? email)
    {
        var user = new ApplicationUser { Email = email, EmailConfirmed = true };

        Assert.False(EmailPasswordResetService.HasRecoverableEmail(user));
    }
}
