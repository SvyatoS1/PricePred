using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;

namespace PricePred.Web.Auth;

internal static class AuthPrincipal
{
    /// <summary>Operations: the background-jobs dashboard and on-demand job runs.</summary>
    public const string AdministratorsPolicy = "Administrators";

    public const string SecurityStampClaim = "pricepred:security_stamp";

    public static ClaimsPrincipal CreatePrincipal(AuthenticatedUser user)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Email),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim(SecurityStampClaim, user.SecurityStamp.ToString()),
        }, CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>
    /// True while this session still speaks for a user who exists, is active, has this role and has not changed password since.
    /// The cookie alone cannot know: it is signed, but it was issued in the past.
    /// </summary>
    public static async Task<bool> IsCurrentAsync(ClaimsPrincipal principal, IUserAuthenticator authenticator, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || !Enum.TryParse<UserRole>(principal.FindFirstValue(ClaimTypes.Role), out var role)
            || !Guid.TryParse(principal.FindFirstValue(SecurityStampClaim), out var stamp))
            return false;   // a principal without our claims is not ours

        return await authenticator.IsStillValidAsync(id, role, stamp, ct);
    }

    /// <summary>Only same-site relative paths are honoured after login; anything else would be an open redirect.</summary>
    public static string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl)
        && returnUrl[0] == '/'
        && (returnUrl.Length == 1 || (returnUrl[1] != '/' && returnUrl[1] != '\\'))
        && !returnUrl.Contains("://", StringComparison.Ordinal)
        // Browsers silently drop tab/CR/LF inside a URL, so "/<TAB>/evil.com" would become "//evil.com": no control chars,
        // and no backslash anywhere (browsers treat it as a slash).
        && !returnUrl.Any(c => char.IsControl(c) || c == '\\')
            ? returnUrl
            : "/";
}
