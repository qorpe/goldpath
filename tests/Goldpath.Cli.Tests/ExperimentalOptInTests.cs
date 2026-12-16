using Xunit;

namespace Goldpath.Cli.Tests;

/// <summary>
/// The [Experimental] opt-in (GA readiness §8.3 Q4, #400). Goldpath.Approvals raises GPEXP001 and
/// Goldpath.FileExchange raises GPEXP002 as an ERROR wherever a project uses their types, so a
/// CLI-grown app that does not opt in stops compiling — and an opt-in without its justification
/// is the suppression ADR-0005 forbids.
/// </summary>
public class ExperimentalOptInTests
{
    private static int Add(string feature, FakeApp app)
        => CliRunner.Run(["add", "feature", feature, "--path", app.Root], new FakeProcessRunner(), TextWriter.Null, TextWriter.Null);

    private static int Count(string text, string marker)
        => text.Split(marker).Length - 1;

    [Theory]
    [InlineData("approvals", "GPEXP001", "Goldpath.Approvals", "T21")]
    [InlineData("fileexchange", "GPEXP002", "Goldpath.FileExchange", "T22")]
    public void The_recipe_opts_the_app_in_with_its_justification(string feature, string id, string package, string thread)
    {
        using var app = new FakeApp();

        Assert.Equal(0, Add(feature, app));

        var project = app.Read(app.ApiProject);
        Assert.Contains($"<NoWarn>$(NoWarn);{id}</NoWarn>", project, StringComparison.Ordinal);
        Assert.Contains($"justified (ADR-0005): {id} ({package}) ships outside the 1.x SemVer promise", project, StringComparison.Ordinal);
        Assert.Contains($"until {thread}'s adopter proof lifts the mark", project, StringComparison.Ordinal);
        Assert.Contains(ExperimentalOptIn.SupportSection, project, StringComparison.Ordinal);
    }

    [Fact]
    public void A_feature_without_an_experimental_package_writes_no_opt_in()
    {
        using var app = new FakeApp();

        Assert.Equal(0, Add("archival", app));

        Assert.DoesNotContain("GPEXP", app.Read(app.ApiProject), StringComparison.Ordinal);
    }

    [Fact]
    public void Both_features_opt_in_once_each_and_the_project_stays_well_formed()
    {
        using var app = new FakeApp();

        Assert.Equal(0, Add("approvals", app));
        Assert.Equal(0, Add("fileexchange", app));

        var project = app.Read(app.ApiProject);
        Assert.Equal(1, Count(project, ";GPEXP001</NoWarn>"));
        Assert.Equal(1, Count(project, ";GPEXP002</NoWarn>"));
        _ = System.Xml.Linq.XDocument.Parse(project);   // still a project file MSBuild can read
    }

    [Fact]
    public void Clean_architecture_opts_in_every_project_that_compiles_the_types()
    {
        // The packages anchor rides the Infrastructure csproj; Program.cs still compiles in the
        // web project, which reaches the package transitively and raises the id just the same.
        using var app = new FakeApp();
        var infrastructure = Path.Combine(app.Root, "src/Shop.Infrastructure/Shop.Infrastructure.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(infrastructure)!);
        File.WriteAllText(infrastructure, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <!-- goldpath:features packages — the drift profile is the source of these rows -->
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(app.ApiProject, app.Read(app.ApiProject)
            .Replace("goldpath:features packages", "packages live with the Infrastructure project"));

        Assert.Equal(0, Add("approvals", app));

        Assert.Contains("<PackageReference Include=\"Goldpath.Approvals\" />", app.Read(infrastructure), StringComparison.Ordinal);
        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", app.Read(infrastructure), StringComparison.Ordinal);
        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", app.Read(app.ApiProject), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<NoWarn>$(NoWarn);GPEXP001</NoWarn>")]
    [InlineData("<NoWarn>CS1591;GPEXP001;NU1603</NoWarn>")]
    [InlineData("<NoWarn Condition=\"true\">$(NoWarn), GPEXP001</NoWarn>")]
    public void A_project_already_opted_in_is_left_byte_identical(string noWarn)
    {
        var project = $"<Project>\n  <PropertyGroup>\n    {noWarn}\n  </PropertyGroup>\n</Project>\n";

        Assert.Same(project, ExperimentalOptIn.Ensure(project, "GPEXP001"));
    }

    [Theory]
    [InlineData("<NoWarn>$(NoWarn);GPEXP0012</NoWarn>")]   // a longer id is another id
    [InlineData("<NoWarn>$(NoWarn);gpexp001</NoWarn>")]    // the id is compared exactly, as the compiler does not
    [InlineData("<!-- <NoWarn>$(NoWarn);GPEXP001</NoWarn> -->")]   // a commented-out opt-in suppresses nothing
    [InlineData("<NoWarn>$(NoWarn);GPEXP002</NoWarn>")]            // the other package's id
    public void Only_a_whole_token_of_the_same_id_counts_as_opted_in(string noWarn)
    {
        var project = $"<Project>\n  <PropertyGroup>\n    {noWarn}\n  </PropertyGroup>\n</Project>\n";

        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", ExperimentalOptIn.Ensure(project, "GPEXP001"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_without_a_property_group_takes_the_block_before_its_end_and_keeps_crlf()
    {
        var project = "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n</Project>\r\n";

        var edited = ExperimentalOptIn.Ensure(project, "GPEXP002");

        Assert.EndsWith("  </PropertyGroup>\r\n\r\n</Project>\r\n", edited, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r", edited, StringComparison.Ordinal);
        Assert.Equal(0, edited.Replace("\r\n", "", StringComparison.Ordinal).Count(c => c == '\n'));
        _ = System.Xml.Linq.XDocument.Parse(edited);
    }

    [Fact]
    public void An_id_goldpath_does_not_ship_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ExperimentalOptIn.Block("GPEXP003"));
        Assert.Throws<ArgumentException>(() => ExperimentalOptIn.Ensure("<Project></Project>", "gpexp001"));
    }

    /// <summary>
    /// A CLI-grown app and a generated one carry the same opt-in, character for character:
    /// the template's block under its feature symbol is the CLI's block.
    /// </summary>
    [Theory]
    [InlineData("templates/goldpath-solution/src/GoldpathTemplate.Api/GoldpathTemplate.Api.csproj", "UseApprovals", "GPEXP001")]
    [InlineData("templates/goldpath-solution/src/GoldpathTemplate.Api/GoldpathTemplate.Api.csproj", "UseFileExchange", "GPEXP002")]
    [InlineData("templates/goldpath-solution/src/GoldpathTemplate.Infrastructure/GoldpathTemplate.Infrastructure.csproj", "UseApprovals", "GPEXP001")]
    [InlineData("templates/goldpath-solution/src/GoldpathTemplate.Infrastructure/GoldpathTemplate.Infrastructure.csproj", "UseFileExchange", "GPEXP002")]
    [InlineData("templates/goldpath-worker/src/GoldpathWorker.Host/GoldpathWorker.Host.csproj", "UseFileExchange", "GPEXP002")]
    public void The_template_emits_the_same_block_under_the_feature_symbol(string relative, string symbol, string id)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var template = File.ReadAllText(Path.Combine(root, relative)).Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains($"  <!--#if ({symbol}) -->\n{ExperimentalOptIn.Block(id)}  <!--#endif -->\n", template, StringComparison.Ordinal);
    }
}
