using System.Text.RegularExpressions;

namespace Goldpath.Cli;

/// <summary>
/// The justified opt-in to a package shipped under <c>[Experimental]</c> (GA readiness §8.3, Q4):
/// <c>Goldpath.Approvals</c> raises <c>GPEXP001</c> and <c>Goldpath.FileExchange</c> raises
/// <c>GPEXP002</c> wherever a project uses them, as an error. The opt-in is a suppression, and
/// ADR-0005 forbids one without its justification, so the block carries it — the same block,
/// character for character, that the templates emit under the same feature.
/// </summary>
public static partial class ExperimentalOptIn
{
    /// <summary>Where every id's meaning, opt-in and lift condition are written down.</summary>
    public const string SupportSection = "https://github.com/qorpe/goldpath/blob/main/docs/guide/support-policy.md#experimental-surfaces";

    private static readonly Dictionary<string, (string Package, string Thread)> s_ids = new(StringComparer.Ordinal)
    {
        ["GPEXP001"] = ("Goldpath.Approvals", "T21"),
        ["GPEXP002"] = ("Goldpath.FileExchange", "T22"),
    };

    /// <summary>The opt-in block for <paramref name="id"/>, its lines joined by <paramref name="newline"/>, ending in one.</summary>
    /// <exception cref="ArgumentException">The id is not one Goldpath ships.</exception>
    public static string Block(string id, string newline = "\n")
    {
        if (!s_ids.TryGetValue(id, out var owner))
        {
            throw new ArgumentException($"'{id}' is not a Goldpath [Experimental] id ({string.Join(", ", s_ids.Keys)}).", nameof(id));
        }

        string[] lines =
        [
            $"  <!-- [Experimental] opt-in, justified (ADR-0005): {id} ({owner.Package}) ships outside the 1.x SemVer promise",
            $"       until {owner.Thread}'s adopter proof lifts the mark in a 1.x minor ({SupportSection}). -->",
            "  <PropertyGroup>",
            $"    <NoWarn>$(NoWarn);{id}</NoWarn>",
            "  </PropertyGroup>",
        ];
        return string.Join(newline, lines) + newline;
    }

    /// <summary>
    /// The project with <paramref name="id"/> opted in: unchanged when a <c>NoWarn</c> already
    /// names it (a second run, or the team got there first); otherwise the block lands after the
    /// first <c>PropertyGroup</c>, where the template puts it, or before <c>&lt;/Project&gt;</c>
    /// in a project that has none.
    /// </summary>
    /// <exception cref="ArgumentException">The id is not one Goldpath ships.</exception>
    public static string Ensure(string project, string id)
    {
        _ = Block(id);   // refuse an id Goldpath does not ship before reading anything
        if (OptedIn(project, id))
        {
            return project;
        }

        var newline = project.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var group = project.IndexOf("</PropertyGroup>", StringComparison.Ordinal);
        if (group >= 0)
        {
            var lineEnd = project.IndexOf('\n', group);
            var at = lineEnd < 0 ? project.Length : lineEnd + 1;
            return project.Insert(at, newline + Block(id, newline));
        }

        var end = project.LastIndexOf("</Project>", StringComparison.Ordinal);
        if (end < 0)
        {
            throw new CliFailureException($"a project file without </Project> cannot take the {id} opt-in — add it by hand: <NoWarn>$(NoWarn);{id}</NoWarn>.");
        }

        return project.Insert(end, Block(id, newline) + newline);
    }

    /// <summary>
    /// Whether a <c>NoWarn</c> element of <paramref name="project"/> already names <paramref name="id"/>,
    /// as a whole token and outside a comment — a commented-out opt-in suppresses nothing.
    /// </summary>
    public static bool OptedIn(string project, string id)
        => NoWarnElement().Matches(Comment().Replace(project, string.Empty)).Any(m => m.Groups["ids"].Value
            .Split([';', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Contains(id, StringComparer.Ordinal));

    [GeneratedRegex(@"<NoWarn(?:\s[^>]*)?>(?<ids>[^<]*)</NoWarn>", RegexOptions.CultureInvariant)]
    private static partial Regex NoWarnElement();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Comment();
}
