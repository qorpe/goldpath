using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Xml.Linq;

namespace Goldpath.Cli;

/// <summary>
/// The justified opt-in to a package shipped under <c>[Experimental]</c> (GA readiness §8.3, Q4):
/// <c>Goldpath.Approvals</c> raises <c>GPEXP001</c> and <c>Goldpath.FileExchange</c> raises
/// <c>GPEXP002</c> wherever a project uses them, as an error. The opt-in is a suppression, and
/// ADR-0005 forbids one without its justification, so the block carries it — the same block,
/// character for character, that the templates emit under the same feature.
/// </summary>
public static class ExperimentalOptIn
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
    /// The project with <paramref name="id"/> opted in: unchanged when <see cref="OptedIn"/> already
    /// holds (a second run, or the team got there first); otherwise the block lands as a direct,
    /// unconditioned child of <c>&lt;Project&gt;</c> — after the first top-level unconditioned
    /// <c>PropertyGroup</c>, where the template puts it, or before <c>&lt;/Project&gt;</c> in a
    /// project that has none. The positions are read from the XML, never found by searching the
    /// text, and the result is re-read before it is returned: an edit that does not leave a
    /// well-formed project in which <see cref="OptedIn"/> holds is refused rather than written.
    /// </summary>
    /// <exception cref="ArgumentException">The id is not one Goldpath ships.</exception>
    /// <exception cref="CliFailureException">The project cannot be read as XML, or no position yields an effective opt-in.</exception>
    public static string Ensure(string project, string id)
    {
        _ = Block(id);   // refuse an id Goldpath does not ship before reading anything
        var handEdit = $"add it by hand as a top-level, unconditioned <PropertyGroup><NoWarn>$(NoWarn);{id}</NoWarn></PropertyGroup>";
        if (!TryParse(project, out _))
        {
            throw new CliFailureException($"the project file is not well-formed XML, so it cannot take the {id} opt-in — {handEdit}.");
        }

        if (OptedIn(project, id))
        {
            return project;
        }

        var newline = project.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var (afterGroup, beforeEnd) = Positions(project);
        var candidates = new List<string>(2);
        if (afterGroup is { } after)
        {
            candidates.Add(project.Insert(after, newline + newline + Block(id, newline).TrimEnd('\r', '\n')));
        }

        if (beforeEnd is { } end)
        {
            var lineStart = end == 0 || project[end - 1] == '\n';
            candidates.Add(project.Insert(end, (lineStart ? "" : newline) + Block(id, newline) + newline));
        }

        foreach (var edited in candidates)
        {
            if (TryParse(edited, out _) && OptedIn(edited, id))
            {
                return edited;
            }
        }

        throw new CliFailureException($"the {id} opt-in could not be placed where it applies to every configuration — {handEdit}.");
    }

    /// <summary>
    /// Whether <paramref name="id"/> is suppressed in EVERY configuration of <paramref name="project"/>,
    /// read the way MSBuild evaluates <c>NoWarn</c>, in document order. A <c>NoWarn</c> naming the id
    /// counts only as a direct child of a top-level <c>PropertyGroup</c> where neither carries a
    /// <c>Condition</c>; one that is conditioned, nested (<c>Choose</c>, <c>Target</c>) or commented out
    /// counts for nothing; and any later <c>NoWarn</c> that does not keep <c>$(NoWarn)</c> may replace
    /// the list, so it undoes the opt-in. A project that is not well-formed XML is never opted in.
    /// Fail-closed: writing the block twice is harmless, a missed opt-in is a red build.
    /// </summary>
    public static bool OptedIn(string project, string id)
    {
        if (!TryParse(project, out var document) || document.Root is not { } root)
        {
            return false;
        }

        var opted = false;
        foreach (var noWarn in root.Descendants().Where(e => e.Name.LocalName == "NoWarn"))
        {
            var unconditioned = noWarn.Attribute("Condition") is null
                && noWarn.Parent is { } group && group.Name.LocalName == "PropertyGroup" && group.Attribute("Condition") is null
                && group.Parent == root;
            var value = noWarn.Value;
            var names = value.Split([';', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Contains(id, StringComparer.Ordinal);
            if (unconditioned && names)
            {
                opted = true;
            }
            else if (!value.Contains("$(NoWarn)", StringComparison.OrdinalIgnoreCase))
            {
                opted = false;   // may replace the list in some configuration
            }
        }

        return opted;
    }

    // A project file has no business declaring a DTD; refusing one keeps entity expansion out of the CLI.
    private static readonly XmlReaderSettings s_settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    private static bool TryParse(string project, [NotNullWhen(true)] out XDocument? document)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(project), s_settings);
            document = XDocument.Load(reader);
            return true;
        }
        catch (XmlException)
        {
            document = null;
            return false;
        }
    }

    /// <summary>
    /// The text offsets just after the first top-level unconditioned <c>&lt;/PropertyGroup&gt;</c>
    /// and at the root's end tag, read from the XML reader's own positions.
    /// </summary>
    private static (int? AfterGroup, int? BeforeEnd) Positions(string project)
    {
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < project.Length; i++)
        {
            // A line ends where XML says one does: "\n", "\r\n", or a "\r" on its own.
            if (project[i] == '\n' || (project[i] == '\r' && (i + 1 == project.Length || project[i + 1] != '\n')))
            {
                lineStarts.Add(i + 1);
            }
        }

        int OffsetOf(IXmlLineInfo info) => lineStarts[info.LineNumber - 1] + info.LinePosition - 1;
        bool IsEndTag(int nameOffset) => nameOffset >= 2 && string.CompareOrdinal(project, nameOffset - 2, "</", 0, 2) == 0;

        int? afterGroup = null, beforeEnd = null;
        var candidate = false;
        using var reader = XmlReader.Create(new StringReader(project), s_settings);
        var info = (IXmlLineInfo)reader;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
            {
                candidate = afterGroup is null && !reader.IsEmptyElement && reader.LocalName == "PropertyGroup" && reader.GetAttribute("Condition") is null;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == 1 && candidate && afterGroup is null)
            {
                var name = OffsetOf(info);
                afterGroup = IsEndTag(name) ? project.IndexOf('>', name) + 1 : null;
                candidate = false;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == 0)
            {
                var name = OffsetOf(info);   // the reader points at the name, after "</"
                beforeEnd = IsEndTag(name) ? name - 2 : null;
            }
        }

        return (afterGroup, beforeEnd);
    }
}
