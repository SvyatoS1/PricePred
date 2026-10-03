using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Application.Common.Interfaces;
using PricePred.Web.Auth;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(IUserAuthenticator authenticator) : ControllerBase
{
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var user = await authenticator.ValidateCredentialsAsync(request.Email, request.Password, ct);
        if (user is null) return Unauthorized(new ReasonResponse("Invalid email or password."));

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthPrincipal.CreatePrincipal(user));
        return Ok(new LoginResponse(user.Email, user.Role.ToString()));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return NoContent();
    }
}
