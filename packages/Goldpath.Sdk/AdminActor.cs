using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Goldpath;

/// <summary>
/// Who acts on an admin surface (#487, threat model T-APR-12; campaign RFC R3.7). The actor is the principal's id
/// derived exactly as Goldpath.Auth's <c>HttpClaimsAuthorizationContext.UserId</c> (Mediant's
/// <c>IAuthorizationContext.UserId</c>, which issue #487 and the campaign RFC call <c>ICurrentUser.UserId</c>) derives
/// it: <see cref="ClaimTypes.NameIdentifier"/>, then <c>sub</c>, then the identity's name. An app that files work
/// under that id and an operator who decides or audits it on an admin surface are then compared in ONE identifier
/// space, which is what four-eyes needs. Internal by design: every first-party admin surface compiles against this one copy, so the derivation
/// cannot drift per package, and it adds nothing to the public surface.
/// </summary>
internal static class AdminActor
{
    /// <summary>The actor on a surface mapped with <c>exposeUnsecured: true</c> when the caller carries no id (T-ADM-09, A1).</summary>
    internal const string Anonymous = "anonymous";

    /// <summary>The refusal a verb on a secured surface answers when the principal carries no id at all.</summary>
    internal const string NoStableIdRefusal =
        "this verb needs an identity the audit trail and the four-eyes rule can name: the principal carries no NameIdentifier, sub or name claim";

    /// <summary>
    /// The longest id an admin verb accepts: the narrowest actor column a first-party surface stores it in (Approvals'
    /// <c>RequestedBy</c>, <c>DecidedBy</c> and <c>SignedBy</c>, 128). A longer id would fail the write, or, cut to fit,
    /// stop matching the requester's id, so four-eyes would compare two different strings.
    /// </summary>
    internal const int MaxLength = 128;

    /// <summary>The refusal a verb on a secured surface answers when the principal's id does not fit <see cref="MaxLength"/>.</summary>
    internal const string TooLongRefusal =
        "this verb needs an identity of at most 128 characters: the principal's id is longer than the audit trail can hold whole";

    /// <summary>
    /// Why a verb on a secured surface may not run as <paramref name="user"/>, or null when it may: the principal has
    /// an id, and the id fits <see cref="MaxLength"/>.
    /// </summary>
    internal static string? Refusal(ClaimsPrincipal? user)
        => StableId(user) switch
        {
            null => NoStableIdRefusal,
            { Length: > MaxLength } => TooLongRefusal,
            _ => null,
        };

    /// <summary>
    /// The principal's id, or null when it has none. Mirrors <c>IAuthorizationContext.UserId</c> claim for claim, so
    /// an empty id there is no id here (<c>AdminActorParityTests</c> holds the two together).
    /// </summary>
    internal static string? StableId(ClaimsPrincipal? user)
    {
        var id = user?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user?.FindFirstValue("sub")
            ?? user?.Identity?.Name;
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    /// The actor to record or to compare: the principal's id, or <see cref="Anonymous"/>. A verb on a secured surface
    /// never sees <see cref="Anonymous"/>, because <see cref="AdminSurfaceGuard"/> refuses it first.
    /// </summary>
    internal static string Of(HttpContext http) => StableId(http.User) ?? Anonymous;
}
