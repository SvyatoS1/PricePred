using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Identity;

/// <summary>Checks credentials against the Users table with the framework's PBKDF2 password hasher.</summary>
internal sealed class UserAuthenticator(AppDbContext db) : IUserAuthenticator
{
    private static readonly PasswordHasher<User> Hasher = new();

    // Verified against when the email is unknown, so a miss costs the same as a wrong password (no user enumeration by timing).
    private static readonly string DummyHash = Hasher.HashPassword(new User(), Guid.NewGuid().ToString("N"));

    public async Task<AuthenticatedUser?> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password)) return null;

        var normalized = email.Trim();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == normalized, ct);
        var result = Hasher.VerifyHashedPassword(user ?? new User(), user?.PasswordHash ?? DummyHash, password);

        return user is not null && result != PasswordVerificationResult.Failed
            ? new AuthenticatedUser(user.Id, user.Email, user.Role)
            : null;
    }

    public Task<bool> IsStillValidAsync(Guid userId, Domain.Enums.UserRole role, CancellationToken ct = default) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.Role == role, ct);

    public static string Hash(string password) => Hasher.HashPassword(new User(), password);
}
