using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Goldpath.Approvals.Tests;

/// <summary>
/// #487 (threat model T-APR-12) on a SECURED Approvals admin surface. The decider is the principal's id, derived as
/// <c>IAuthorizationContext.UserId</c> derives it (NameIdentifier, then sub, then the name), never <c>Identity.Name</c> alone.
/// So a requester who filed through the engine as their <c>UserId</c> cannot approve their own request on the admin
/// route, whatever display name their token carries. A principal with no id is refused in words, instead of
/// deciding as <c>anonymous</c>.
/// </summary>
public sealed class ApprovalAdminActorTests : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly GoldpathApprovalEngine _engine;
    private readonly IGoldpathApprovalStore _store;

    public ApprovalAdminActorTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddAuthentication(ClaimsFromHeaders.Name)
            .AddScheme<AuthenticationSchemeOptions, ClaimsFromHeaders>(ClaimsFromHeaders.Name, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(GoldpathPolicies.Ops, policy => policy.RequireRole(GoldpathPolicies.Ops))
            .AddPolicy(GoldpathPolicies.OpsRead, policy => policy.RequireRole(GoldpathPolicies.Ops, GoldpathPolicies.OpsRead));
        builder.AddGoldpathApprovals(approvals => approvals
            .AddLadder("credit-limit", l => l.TopRung("manager", TimeSpan.FromHours(8))));
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGoldpathApprovalsAdmin();   // secured: the ops floor applies
        _app.Start();
        _engine = _app.Services.GetRequiredService<GoldpathApprovalEngine>();
        _store = _app.Services.GetRequiredService<IGoldpathApprovalStore>();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A client whose every request carries these claims (and goldpath-ops plus the rung's role).</summary>
    private HttpClient As(params (string Type, string Value)[] claims)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(ClaimsFromHeaders.Header,
            string.Join(';', claims.Select(c => $"{c.Type}={c.Value}").Append($"{ClaimTypes.Role}={GoldpathPolicies.Ops}").Append($"{ClaimTypes.Role}=manager")));
        return client;
    }

    private static async Task<(HttpStatusCode Status, string Message)> ApproveAsync(HttpClient client, Guid id)
    {
        var response = await client.PostAsJsonAsync($"/goldpath/admin/approvals/requests/{id}/approve", new { role = "manager", reason = "ok" });
        var envelope = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, envelope.GetProperty("message").GetString()!);
    }

    private async Task<GoldpathApprovalRequest> RequestAsync(string requestedBy)
        => await _engine.RequestAsync("credit-limit", "K-1", 10m, requestedBy);

    [Fact]
    public async Task A_requester_authenticated_by_sub_only_cannot_approve_their_own_request_on_the_admin_route()
    {
        // The app filed it as its UserId, which is the sub for this token (no NameIdentifier, no name).
        var request = await RequestAsync("u-1");

        var (status, message) = await ApproveAsync(As(("sub", "u-1"), ("preferred_username", "maker")), request.Id);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(nameof(GoldpathApprovalDecisionOutcome.FourEyesViolation), message);
        Assert.Equal(GoldpathApprovalStatus.Pending, (await _store.GetAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task A_display_name_beside_the_NameIdentifier_does_not_open_a_second_identity()
    {
        // The case measured on 2026-10-29: NameIdentifier u-1 and a mapped name; filed by u-1.
        var request = await RequestAsync("u-1");

        var (status, message) = await ApproveAsync(As((ClaimTypes.NameIdentifier, "u-1"), (ClaimTypes.Name, "maker-name")), request.Id);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(nameof(GoldpathApprovalDecisionOutcome.FourEyesViolation), message);
    }

    [Fact]
    public async Task A_second_person_decides_and_the_trail_names_them_by_their_id()
    {
        var request = await RequestAsync("u-1");

        var (status, message) = await ApproveAsync(As(("sub", "u-2"), ("preferred_username", "checker")), request.Id);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(nameof(GoldpathApprovalDecisionOutcome.Applied), message);
        Assert.Equal("u-2", (await _store.GetAsync(request.Id))!.DecidedBy);
    }

    [Theory]
    [InlineData("")]                 // no id claim at all: roles only
    [InlineData("sub=")]             // an empty sub is no id, as IAuthorizationContext.UserId reads it
    [InlineData("preferred_username=maker;client_id=svc")]   // only claims the id derivation does not read
    public async Task A_principal_with_no_id_is_refused_in_words_and_decides_nothing(string claims)
    {
        var request = await RequestAsync("u-1");
        var pairs = claims.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Split('=', 2)).Select(p => (p[0], p[1])).ToArray();

        var (status, message) = await ApproveAsync(As(pairs), request.Id);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("this verb needs an identity the audit trail and the four-eyes rule can name: the principal carries no NameIdentifier, sub or name claim", message);
        Assert.Equal(GoldpathApprovalStatus.Pending, (await _store.GetAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task An_id_of_128_characters_decides_and_one_of_129_is_refused_before_it_is_cut_to_fit()
    {
        var fits = new string('a', 128);
        var request = await RequestAsync("u-1");
        var (status, _) = await ApproveAsync(As(("sub", fits)), request.Id);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(fits, (await _store.GetAsync(request.Id))!.DecidedBy);

        var second = await RequestAsync("u-1");
        var (refusedStatus, message) = await ApproveAsync(As(("sub", new string('a', 129))), second.Id);
        Assert.Equal(HttpStatusCode.Forbidden, refusedStatus);
        Assert.Equal("this verb needs an identity of at most 128 characters: the principal's id is longer than the audit trail can hold whole", message);
        Assert.Equal(GoldpathApprovalStatus.Pending, (await _store.GetAsync(second.Id))!.Status);
    }

    [Fact]
    public async Task A_principal_with_no_id_still_reads_the_surface()
    {
        await RequestAsync("u-1");

        var response = await As().GetAsync("/goldpath/admin/approvals/requests?take=5");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Signs every request in with the claims its header names (<c>type=value;type=value</c>).</summary>
    private sealed class ClaimsFromHeaders(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "claims-from-headers";
        public const string Header = "X-Test-Claims";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var raw = Request.Headers[Header].ToString();
            if (raw.Length == 0)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = raw.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .Select(pair => new Claim(pair[0], pair[1]));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Name)));
        }
    }
}
