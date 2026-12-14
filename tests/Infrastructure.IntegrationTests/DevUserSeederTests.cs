using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Seeding;

namespace PricePred.Infrastructure.IntegrationTests;

[Collection(DatabaseCollection.Name)]
public class DevUserSeederTests(DatabaseFixture db)
{
    [RequiresDockerFact]
    public async Task EnsureAsync_CreatesAdminAndManagerWithHashedPasswordsAndIsIdempotent()
    {
        await using var ctx = await db.CreateIsolatedOwnerContextAsync();

        var first = await DevUserSeeder.EnsureAsync(ctx, "S3cret-test-password!");
        var second = await DevUserSeeder.EnsureAsync(ctx, "another-password");

        Assert.Equal(2, first.Count);
        Assert.Empty(second);
        var users = await ctx.Users.AsNoTracking().OrderBy(u => u.Email).ToListAsync();
        Assert.Equal(new[] { UserRole.Administrator, UserRole.PricingManager }, users.Select(u => u.Role));
        Assert.All(users, u => Assert.DoesNotContain("S3cret", u.PasswordHash)); // never stored in clear text

        var authenticator = new UserAuthenticator(ctx, new LoginLockoutOptions(), TimeProvider.System);
        Assert.Equal(LoginOutcome.Succeeded, (await authenticator.ValidateCredentialsAsync("manager@pricepred.local", "S3cret-test-password!")).Outcome);
        Assert.Equal(LoginOutcome.InvalidCredentials, (await authenticator.ValidateCredentialsAsync("manager@pricepred.local", "another-password")).Outcome); // second call changed nothing
        Assert.Equal(LoginOutcome.InvalidCredentials, (await authenticator.ValidateCredentialsAsync("nobody@pricepred.local", "S3cret-test-password!")).Outcome);
        Assert.Equal(LoginOutcome.InvalidCredentials, (await authenticator.ValidateCredentialsAsync("", "")).Outcome);
    }
}
