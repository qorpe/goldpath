using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Goldpath.Tests.Integration;

/// <summary>
/// #487 (threat model T-APR-12): the admin surfaces' actor (Goldpath.Sdk's <c>AdminActor</c>) and the id an app files
/// work under (Goldpath.Auth's <see cref="HttpClaimsAuthorizationContext.UserId"/>) are ONE identifier space. Four-eyes
/// on the Approvals admin route compares the two, so any principal on which they disagree is a self-approval waiting
/// to happen. Every shape below must give the same answer from both, an empty id there being "no id" here.
/// </summary>
public class AdminActorParityTests
{
    public static TheoryData<string> Principals => new()
    {
        "",
        $"{ClaimTypes.NameIdentifier}=u-1",
        "sub=u-1",
        $"{ClaimTypes.Name}=alice",
        $"{ClaimTypes.NameIdentifier}=u-1;sub=s-1;{ClaimTypes.Name}=alice",
        $"sub=s-1;{ClaimTypes.Name}=alice",
        "sub=s-1;preferred_username=alice;name=Alice A.",
        "client_id=svc;azp=svc",
        "sub=",
        $"{ClaimTypes.NameIdentifier}=;sub=s-1",
        $"{ClaimTypes.NameIdentifier}=U-1",
        $"{ClaimTypes.NameIdentifier}=İstanbul-ı",
    };

    [Theory]
    [MemberData(nameof(Principals))]
    public void The_admin_actor_is_the_id_the_authorization_context_gives(string claims)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            claims.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Select(p => new Claim(p[0], p[1])),
            "test"));
        var context = new HttpClaimsAuthorizationContext(new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } });

        var userId = context.UserId;
        var actor = AdminActor.StableId(principal);

        Assert.Equal(userId.Length == 0 ? null : userId, actor);
    }

    [Fact]
    public void A_principal_with_no_id_is_anonymous_only_where_the_surface_is_unsecured()
        => Assert.Equal(AdminActor.Anonymous, AdminActor.Of(new DefaultHttpContext()));
}
