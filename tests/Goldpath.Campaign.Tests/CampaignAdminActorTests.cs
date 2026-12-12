using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Goldpath.Campaign.Tests;

/// <summary>
/// #487 (threat model T-APR-12; campaign RFC R3.7's prerequisite) on a SECURED Campaign admin surface. It uses the
/// same actor derivation as the Approvals surface (Goldpath.Sdk's AdminActor). The audit names the principal by the
/// id <c>IAuthorizationContext.UserId</c> yields (a <c>sub</c>-only token is named by its sub, not "anonymous"). A principal
/// with no id is refused a verb in words, and the refused verb changes nothing.
/// </summary>
public sealed class CampaignAdminActorTests : IAsyncDisposable
{
    private const string Header = "X-Test-Claims";
    private const string NoId =
        "this verb needs an identity the audit trail and the four-eyes rule can name: the principal carries no NameIdentifier, sub or name claim";

    private readonly CampaignFixture _fixture = new(sourceSize: 3);
    private readonly WebApplication _app;

    public CampaignAdminActorTests()
    {
        var engine = new GoldpathCampaignEngine<CampaignTestContext>(
            _fixture.Options, TimeProvider.System, NullLogger<GoldpathCampaignEngine<CampaignTestContext>>.Instance);
        var admin = new GoldpathCampaignAdminService<CampaignTestContext>(
            _fixture.Options, engine, _fixture.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<GoldpathCampaignAdminService<CampaignTestContext>>.Instance);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddDbContext<CampaignTestContext>(o => o.UseSqlite(_fixture.Connection));
        builder.Services.AddSingleton(admin);
        builder.Services.AddAuthentication(ClaimsFromHeader.Name)
            .AddScheme<AuthenticationSchemeOptions, ClaimsFromHeader>(ClaimsFromHeader.Name, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(GoldpathPolicies.Ops, policy => policy.RequireRole(GoldpathPolicies.Ops))
            .AddPolicy(GoldpathPolicies.OpsRead, policy => policy.RequireRole(GoldpathPolicies.Ops, GoldpathPolicies.OpsRead));
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGoldpathCampaignAdmin<CampaignTestContext>();   // secured: the ops floor applies
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _fixture.Dispose();
    }

    private HttpClient As(string claims)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(Header, string.Join(';', new[] { claims, $"{ClaimTypes.Role}={GoldpathPolicies.Ops}" }.Where(c => c.Length > 0)));
        return client;
    }

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client)
        => client.PostAsJsonAsync("/goldpath/admin/campaign",
            JsonDocument.Parse("""{"type":"winback","name":"actor","policy":{"tps":10,"maxInFlight":5}}""").RootElement);

    [Fact]
    public async Task A_sub_only_operator_is_audited_by_their_sub_not_as_anonymous()
    {
        var created = await CreateAsync(As("sub=u-7;preferred_username=operator"));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = _fixture.Query(db => db.Set<GoldpathCampaign>().AsNoTracking().Single().Id);

        var paused = await As("sub=u-7;preferred_username=operator")
            .PostAsync(string.Create(CultureInfo.InvariantCulture, $"/goldpath/admin/campaign/{id}/pause"), null);
        Assert.True(paused.IsSuccessStatusCode, await paused.Content.ReadAsStringAsync());

        var actors = _fixture.Query(db => db.Set<GoldpathCampaignAudit>().AsNoTracking().Where(a => a.CampaignId == id)
            .Select(a => a.Actor).ToList());
        Assert.Equal(["u-7", "u-7"], actors);
    }

    [Fact]
    public async Task The_NameIdentifier_wins_over_a_display_name_as_the_authorization_context_reads_it()
    {
        var created = await CreateAsync(As($"{ClaimTypes.NameIdentifier}=u-1;{ClaimTypes.Name}=maker-name"));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());

        Assert.Equal("u-1", _fixture.Query(db => db.Set<GoldpathCampaignAudit>().AsNoTracking().Single().Actor));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sub=")]
    [InlineData("preferred_username=operator;client_id=svc")]
    public async Task An_operator_with_no_id_is_refused_a_verb_in_words_and_nothing_is_created(string claims)
    {
        var refused = await CreateAsync(As(claims));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var envelope = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal(NoId, envelope.GetProperty("message").GetString());
        Assert.Equal(0, _fixture.Query(db => db.Set<GoldpathCampaign>().Count()));

        // Reads record no actor, so they stay open to the same principal.
        var listed = await As(claims).GetAsync("/goldpath/admin/campaign");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
    }

    [Fact]
    public async Task A_caller_without_the_ops_role_hears_about_the_role_first()
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(Header, $"{ClaimTypes.Role}={GoldpathPolicies.OpsRead}");

        var refused = await CreateAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var message = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString();
        Assert.StartsWith("this verb needs the goldpath-ops role", message, StringComparison.Ordinal);
    }

    /// <summary>Signs every request in with the claims its header names (<c>type=value;type=value</c>).</summary>
    private sealed class ClaimsFromHeader(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "claims-from-header";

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
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Name)), Name)));
        }
    }
}
