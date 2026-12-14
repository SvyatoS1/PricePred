using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace PricePred.Web.Hubs;

/// <summary>Pushes "RecalculationCompleted" (int count) when the nightly job finishes. Requires a signed-in manager.</summary>
[Authorize(Roles = "PricingManager,Administrator")]
public sealed class PricingHub : Hub
{
    public const string Route = "/pricingHub";
    public const string RecalculationCompleted = "RecalculationCompleted";
}
