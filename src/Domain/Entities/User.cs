using PricePred.Domain.Enums;

namespace PricePred.Domain.Entities;

public class User
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public UserRole Role { get; set; }

    /// <summary>A deactivated user cannot sign in and loses open sessions. Users are never deleted: decisions and audit rows name them.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Copied into the session cookie; replaced when the password changes, which ends every older session.</summary>
    public Guid SecurityStamp { get; set; } = Guid.NewGuid();

    /// <summary>Wrong passwords in a row since the last successful sign-in or lockout.</summary>
    public int FailedLoginCount { get; set; }

    /// <summary>While in the future, sign-in is refused even with the right password.</summary>
    public DateTime? LockoutEndsAt { get; set; }
}
