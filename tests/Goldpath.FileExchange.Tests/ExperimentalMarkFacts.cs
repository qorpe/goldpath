using Goldpath.Testing.Experimental;
using Xunit;

namespace Goldpath.FileExchange.Tests;

/// <summary>The [Experimental] mark as compiled (API-11, #400): see <see cref="ExperimentalMark"/>.</summary>
public class ExperimentalMarkFacts
{
    [Fact]
    public void FileExchange_carries_one_assembly_mark_under_GPEXP002_and_nothing_narrower()
        => ExperimentalMark.HoldsExactly(typeof(IGoldpathFileLedger).Assembly, "GPEXP002");
}
