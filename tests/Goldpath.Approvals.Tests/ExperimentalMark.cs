using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Xunit;

namespace Goldpath.Testing.Experimental;

/// <summary>
/// The [Experimental] mark as COMPILED (GA readiness Q4; API-11, #400): whatever spelling the source
/// used, the package assembly carries exactly one mark, under its review id and the support page's
/// link, and nothing narrower — Q4 marks a package as a whole, one id per package, so a member-level
/// or module-level mark would be a second promise the support page does not describe.
/// Linked into Goldpath.FileExchange.Tests, which holds its own package to GPEXP002.
/// </summary>
internal static class ExperimentalMark
{
    public const string UrlFormat = "https://github.com/qorpe/goldpath/blob/main/docs/guide/support-policy.md#{0}";

    public static void HoldsExactly(Assembly assembly, string id)
    {
        var marks = assembly.GetCustomAttributes<ExperimentalAttribute>().ToList();
        var mark = Assert.Single(marks);
        Assert.Equal(id, mark.DiagnosticId);
        Assert.Equal(UrlFormat, mark.UrlFormat);

        Assert.All(assembly.Modules, module => Assert.Empty(module.GetCustomAttributes<ExperimentalAttribute>()));

        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var narrower = assembly.GetTypes()
            .SelectMany(type => new MemberInfo[] { type }.Concat(type.GetMembers(Declared)))
            .Where(member => member.IsDefined(typeof(ExperimentalAttribute), inherit: false))
            .Select(member => member is Type type ? type.FullName : $"{member.DeclaringType?.FullName}.{member.Name}")
            .ToList();
        Assert.Empty(narrower);
    }
}
