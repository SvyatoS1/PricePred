using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Web.Auth;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(IUserAuthenticator authenticator, ChangeOwnPasswordUseCase changePassword) : ControllerBase
{
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var result = await authenticator.ValidateCredentialsAsync(request.Email, request.Password, ct);
        switch (result)
        {
            case { Outcome: LoginOutcome.Succeeded, User: { } user }:
                await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthPrincipal.CreatePrincipal(user));
                return Ok(new LoginResponse(user.Email, user.Role.ToString()));
            case { Outcome: LoginOutcome.LockedOut, LockedUntil: { } until }:
                return LockedOut(until);
            default:
                return Unauthorized(new ReasonResponse("Invalid email or password."));
        }
    }

    /// <summary>
    /// Replaces the signed-in user's own password. Every other session ends; this one gets a fresh cookie. A wrong current
    /// password counts towards the account lockout.
    /// </summary>
    [HttpPost("password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Forbid();

        var result = await changePassword.ExecuteAsync(userId, User.FindFirstValue(ClaimTypes.Email) ?? "", request.CurrentPassword, request.NewPassword, ct);
        switch (result.Outcome)
        {
            case ChangePasswordOutcome.Changed:
                await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthPrincipal.CreatePrincipal(result.User!));
                return NoContent();
            case ChangePasswordOutcome.WrongCurrentPassword:
                return UnprocessableEntity(new ReasonResponse("The current password is wrong."));
            case ChangePasswordOutcome.LockedOut:
                return LockedOut(result.LockedUntil!.Value);
            case ChangePasswordOutcome.TooShort:
                return UnprocessableEntity(new ReasonResponse($"The new password must have at least {ChangeOwnPasswordUseCase.MinLength} characters."));
            case ChangePasswordOutcome.TooLong:
                return UnprocessableEntity(new ReasonResponse($"The new password must have at most {ChangeOwnPasswordUseCase.MaxLength} characters."));
            case ChangePasswordOutcome.TooObvious:
                return UnprocessableEntity(new ReasonResponse("The new password must differ from the current one and from your email."));
            default:
                return NotFound(new ReasonResponse("The account is not available."));
        }
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return NoContent();
    }

    private ObjectResult LockedOut(DateTime until)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds));
        Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests,
            new ReasonResponse("Too many failed sign-in attempts for this account. Try again later."));
    }
}
