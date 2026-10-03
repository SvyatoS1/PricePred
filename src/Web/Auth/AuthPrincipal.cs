using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using PricePred.Application.Common.Interfaces;

namespace PricePred.Web.Auth;

internal static class AuthPrincipal
{
    public static ClaimsPrincipal CreatePrincipal(AuthenticatedUser user)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Email),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
        }, CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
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
