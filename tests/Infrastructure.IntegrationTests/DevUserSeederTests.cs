using Microsoft.EntityFrameworkCore;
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

        var authenticator = new UserAuthenticator(ctx);
        Assert.NotNull(await authenticator.ValidateCredentialsAsync("manager@pricepred.local", "S3cret-test-password!"));
        Assert.Null(await authenticator.ValidateCredentialsAsync("manager@pricepred.local", "another-password")); // second call changed nothing
        Assert.Null(await authenticator.ValidateCredentialsAsync("nobody@pricepred.local", "S3cret-test-password!"));
        Assert.Null(await authenticator.ValidateCredentialsAsync("", ""));
    }
}
