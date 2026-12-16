using Goldpath.Testing.Experimental;
using Xunit;

namespace Goldpath.Approvals.Tests;

/// <summary>The [Experimental] mark as compiled (API-11, #400): see <see cref="ExperimentalMark"/>.</summary>
public class ExperimentalMarkFacts
{
    [Fact]
    public void Approvals_carries_one_assembly_mark_under_GPEXP001_and_nothing_narrower()
        => ExperimentalMark.HoldsExactly(typeof(GoldpathApprovalEngine).Assembly, "GPEXP001");
}
