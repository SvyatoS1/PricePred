using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;
using PricePred.Web.Auth;
using PricePred.Web.Dashboard;
using PricePred.Web.Hubs;

namespace PricePred.Web.UnitTests;

public class RevalidatingAuthenticationStateProviderTests
{
    private readonly IUserAuthenticator _authenticator = Substitute.For<IUserAuthenticator>();
    private readonly RevalidatingAuthenticationStateProvider _sut;

    public RevalidatingAuthenticationStateProviderTests()
    {
        var services = new ServiceCollection().AddSingleton(_authenticator).BuildServiceProvider();
        _sut = new RevalidatingAuthenticationStateProvider(NullLoggerFactory.Instance, services.GetRequiredService<IServiceScopeFactory>());
    }

    private static readonly Guid Stamp = Guid.NewGuid();

    private static ClaimsPrincipal Principal(Guid id, string role = "PricingManager") =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, role),
            new Claim(AuthPrincipal.SecurityStampClaim, Stamp.ToString()),
        }, "test"));

    [Fact]
    public async Task AUserWhoStillExistsWithTheSameRole_StaysSignedIn()
    {
        var id = Guid.NewGuid();
        _authenticator.IsStillValidAsync(id, UserRole.PricingManager, Stamp, Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await _sut.IsStillValidAsync(Principal(id), default));
    }

    [Fact]
    public async Task ARemovedOrDemotedUser_IsSignedOutOfTheOpenCircuit()
    {
        var id = Guid.NewGuid();
        _authenticator.IsStillValidAsync(id, UserRole.Administrator, Stamp, Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await _sut.IsStillValidAsync(Principal(id, "Administrator"), default));
    }

    [Theory]
    [InlineData("not-a-guid", "PricingManager")]
    [InlineData("11111111-1111-1111-1111-111111111111", "Superuser")]
    [InlineData("11111111-1111-1111-1111-111111111111", "")]
    public async Task APrincipalWithoutOurClaims_IsNotOurs_AndIsSignedOut(string id, string role)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, role),
            new Claim(AuthPrincipal.SecurityStampClaim, Stamp.ToString()),
        }, "test"));

        Assert.False(await _sut.IsStillValidAsync(principal, default));
        await _authenticator.DidNotReceiveWithAnyArgs().IsStillValidAsync(default, default, default, default);
    }

    [Fact]
    public async Task AnonymousVisitors_HaveNothingToRevoke()
    {
        Assert.True(await _sut.IsStillValidAsync(new ClaimsPrincipal(new ClaimsIdentity()), default));
    }
}

public class SignalRRecalculationNotifierTests
{
    private readonly IHubContext<PricingHub> _hub = Substitute.For<IHubContext<PricingHub>>();
    private readonly IClientProxy _all = Substitute.For<IClientProxy>();
    private readonly RecalculationEvents _events = new();

    public SignalRRecalculationNotifierTests()
    {
        var clients = Substitute.For<IHubClients>();
        clients.All.Returns(_all);
        _hub.Clients.Returns(clients);
    }

    [Fact]
    public async Task PushesToTheHubAndToInProcessSubscribers()
    {
        var seen = 0;
        _events.Subscribe(n => { seen = n; return Task.CompletedTask; });

        await new SignalRRecalculationNotifier(_hub, _events).NotifyCompletedAsync(42);

        await _all.Received(1).SendCoreAsync(PricingHub.RecalculationCompleted, Arg.Is<object?[]>(a => (int)a[0]! == 42), Arg.Any<CancellationToken>());
        Assert.Equal(42, seen);
    }

    [Fact]
    public async Task ASubscriberThatNeverFinishes_CannotHoldTheJobHostage_AndTheHubPushHasAlreadyHappened()
    {
        _events.Subscribe(_ => new TaskCompletionSource().Task);   // a stalled circuit
        var sut = new SignalRRecalculationNotifier(_hub, _events, TimeSpan.FromMilliseconds(150));

        var started = DateTime.UtcNow;
        await sut.NotifyCompletedAsync(1);   // must return instead of hanging

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        await _all.Received(1).SendCoreAsync(PricingHub.RecalculationCompleted, Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheHubIsNotifiedFirst_SoExternalClientsNeverWaitForDashboards()
    {
        var order = new List<string>();
        _all.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(_ => { order.Add("hub"); return Task.CompletedTask; });
        _events.Subscribe(_ => { order.Add("dashboards"); return Task.CompletedTask; });

        await new SignalRRecalculationNotifier(_hub, _events).NotifyCompletedAsync(1);

        Assert.Equal(new[] { "hub", "dashboards" }, order);
    }
}
