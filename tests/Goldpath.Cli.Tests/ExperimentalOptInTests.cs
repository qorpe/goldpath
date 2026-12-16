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

        // The DbContext lives in Infrastructure, as the clean template puts it: Program.cs is then the
        // ONLY thing that compiles the types in the web project, so its opt-in is proven by itself.
        File.Move(app.Model, Path.Combine(app.Root, "src/Shop.Infrastructure/ShopDbContext.cs"));

        Assert.Equal(0, Add("approvals", app));

        Assert.Contains("<PackageReference Include=\"Goldpath.Approvals\" />", app.Read(infrastructure), StringComparison.Ordinal);
        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", app.Read(infrastructure), StringComparison.Ordinal);
        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", app.Read(app.ApiProject), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<NoWarn>$(NoWarn);GPEXP001</NoWarn>")]
    [InlineData("<NoWarn>CS1591;GPEXP001;NU1603</NoWarn>")]
    [InlineData("<NoWarn>$(NoWarn), GPEXP001</NoWarn>")]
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
    [InlineData("<NoWarn Condition=\"true\">$(NoWarn);GPEXP001</NoWarn>")]   // conditioned: not judged, so not counted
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

    /// <summary>
    /// The class behind #639's findings 1 and 3: a text heuristic judging MSBuild semantics. Every
    /// shape here must come out well-formed, with the id suppressed in every configuration — the
    /// opt-in a direct, unconditioned child of &lt;Project&gt; that nothing after it replaces.
    /// </summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void Every_project_shape_comes_out_well_formed_and_opted_in_in_every_configuration(string shape, string project)
    {
        var edited = ExperimentalOptIn.Ensure(project, "GPEXP001");

        var root = System.Xml.Linq.XDocument.Parse(edited).Root!;   // well-formed, one root
        var group = Assert.Single(root.Elements(), e => e.Name.LocalName == "PropertyGroup"
            && e.Elements().Any(n => n.Name.LocalName == "NoWarn" && n.Value.Contains("GPEXP001", StringComparison.Ordinal)));
        Assert.Null(group.Attribute("Condition"));
        Assert.True(ExperimentalOptIn.OptedIn(edited, "GPEXP001"), shape);
        Assert.Same(edited, ExperimentalOptIn.Ensure(edited, "GPEXP001"));   // and a second run changes nothing
    }

    public static TheoryData<string, string> Shapes() => new()
    {
        { "P1 single line", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>" },
        { "P2 compact line", "<Project>\n<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup /></Project>\n" },
        { "P6 commented-out group first", "<Project>\n  <!-- an old block, kept for reference:\n  <PropertyGroup><Nullable>disable</Nullable></PropertyGroup>\n  still in the comment -->\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n" },
        { "P7 first group inside Choose/When", "<Project>\n  <Choose>\n    <When Condition=\"'$(Configuration)'=='Debug'\">\n      <PropertyGroup>\n        <DebugType>full</DebugType>\n      </PropertyGroup>\n    </When>\n  </Choose>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n" },
        { "only a conditioned group", "<Project>\n  <PropertyGroup Condition=\"'$(Configuration)'=='Release'\">\n    <Optimize>true</Optimize>\n  </PropertyGroup>\n</Project>\n" },
        { "a conditioned group first", "<Project>\n  <PropertyGroup Condition=\"'$(Configuration)'=='Release'\">\n    <Optimize>true</Optimize>\n  </PropertyGroup>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n" },
        { "a later NoWarn replaces the list", "<Project>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <PropertyGroup>\n    <NoWarn>CS1591</NoWarn>\n  </PropertyGroup>\n</Project>\n" },
        { "an empty first group", "<Project>\n  <PropertyGroup />\n</Project>\n" },
        { "</Project> in a trailing comment", "<Project>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n<!-- </Project> -->\n" },
        { "</PropertyGroup> in an attribute", "<Project Label=\"&lt;/PropertyGroup&gt;\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n" },
        { "the MSBuild namespace", "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n  <PropertyGroup>\n    <TargetFramework>net48</TargetFramework>\n  </PropertyGroup>\n</Project>\n" },
        { "lone CR line ends", "<Project>\r  <PropertyGroup>\r    <TargetFramework>net10.0</TargetFramework>\r  </PropertyGroup>\r</Project>\r" },
        { "tabs", "<Project>\n\t<PropertyGroup>\n\t\t<TargetFramework>net10.0</TargetFramework>\n\t</PropertyGroup>\n</Project>\n" },
    };

    [Theory]
    [InlineData("<Project>\n  <PropertyGroup Condition=\"'$(Configuration)'=='Debug'\">\n    <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n  </PropertyGroup>\n</Project>\n")]   // P3
    [InlineData("<Project>\n  <Choose>\n    <When Condition=\"true\">\n      <PropertyGroup>\n        <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n      </PropertyGroup>\n    </When>\n  </Choose>\n</Project>\n")]
    [InlineData("<Project>\n  <Target Name=\"Before\">\n    <PropertyGroup>\n      <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n    </PropertyGroup>\n  </Target>\n</Project>\n")]
    [InlineData("<Project>\n  <PropertyGroup>\n    <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n  </PropertyGroup>\n  <PropertyGroup>\n    <NoWarn>CS1591</NoWarn>\n  </PropertyGroup>\n</Project>\n")]
    [InlineData("<Project>\n  <PropertyGroup>\n    <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n  </PropertyGroup>\n  <PropertyGroup Condition=\"'$(Configuration)'=='Release'\">\n    <NoWarn>CS1591</NoWarn>\n  </PropertyGroup>\n</Project>\n")]
    [InlineData("<Project>\n  <PropertyGroup>\n    <NoWarn>$(NoWarn);GPEXP001</NoWarn>\n  </PropertyGroup>\n")]   // not well-formed: never opted in
    public void An_opt_in_that_does_not_hold_in_every_configuration_is_not_counted(string project)
    {
        Assert.False(ExperimentalOptIn.OptedIn(project, "GPEXP001"));
    }

    [Theory]
    [InlineData("<Project>\n  <PropertyGroup>\n</Project>\n")]
    [InlineData("<Project>\n  <PropertyGroup />\n")]
    [InlineData("<Project />")]
    [InlineData("<!DOCTYPE Project [<!ENTITY a \"GPEXP001\">]>\n<Project>\n  <PropertyGroup>\n    <NoWarn>&a;</NoWarn>\n  </PropertyGroup>\n</Project>\n")]   // a DTD is refused, never expanded
    [InlineData("")]
    public void A_project_the_opt_in_cannot_be_placed_in_is_refused_with_the_line_to_add_by_hand(string project)
    {
        var failure = Assert.Throws<CliFailureException>(() => ExperimentalOptIn.Ensure(project, "GPEXP001"));

        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_opt_in_leaves_the_whole_app_as_it_was()
    {
        using var app = new FakeApp();
        File.AppendAllText(app.ApiProject, "<!-- a comment the team never closed\n");   // no longer well-formed XML
        var before = new[] { app.ApiProject, app.Manifest, app.Program, app.Model }.ToDictionary(p => p, app.Read);
        var error = new StringWriter();

        var exit = CliRunner.Run(["add", "feature", "approvals", "--path", app.Root], new FakeProcessRunner(), TextWriter.Null, error);

        Assert.NotEqual(0, exit);
        Assert.Contains("<NoWarn>$(NoWarn);GPEXP001</NoWarn>", error.ToString(), StringComparison.Ordinal);
        Assert.All(before, file => Assert.Equal(file.Value, app.Read(file.Key)));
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
