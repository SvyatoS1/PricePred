using Microsoft.EntityFrameworkCore;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Seeding;

/// <summary>Creates one administrator and one pricing manager for local use. Never ships a built-in password.</summary>
public static class DevUserSeeder
{
    public static readonly (string Email, UserRole Role)[] Users =
    {
        ("admin@pricepred.local", UserRole.Administrator),
        ("manager@pricepred.local", UserRole.PricingManager),
    };

    /// <returns>The emails that were created (existing ones are left untouched).</returns>
    public static async Task<IReadOnlyList<string>> EnsureAsync(AppDbContext db, string password, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var created = new List<string>();
        foreach (var (email, role) in Users)
        {
            if (await db.Users.AnyAsync(u => u.Email == email, ct)) continue;
            db.Users.Add(new User { Id = Guid.NewGuid(), Email = email, Role = role, PasswordHash = UserAuthenticator.Hash(password) });
            created.Add(email);
        }
        await db.SaveChangesAsync(ct);
        return created;
    }
}
