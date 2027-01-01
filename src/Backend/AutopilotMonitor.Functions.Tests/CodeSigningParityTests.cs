using System.Text.RegularExpressions;
using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The publisher pin and the payload catalog name live in places that cannot share code: the C#
/// constants (OOBE bootstrap template, agent self-updater), the bootstrap installer, the frozen
/// loader and the release workflow. A drift would make one verifier refuse what the others
/// accept, or the pipeline publish a catalog no device looks for, so each literal is pinned
/// against its constant here.
/// </summary>
public class CodeSigningParityTests
{
    private static readonly Regex ExpectedPublisherLine = new(
        "^\\$ExpectedPublisher = \"(?<pin>[^\"]+)\"\\r?$", RegexOptions.Multiline);

    [Theory]
    [InlineData("Install-AutopilotMonitor.ps1")]
    [InlineData("Start-AutopilotMonitor.ps1")]
    public void Bootstrap_script_pin_matches_the_constant(string scriptName)
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "scripts", "Bootstrap", scriptName));

        var matches = ExpectedPublisherLine.Matches(source);

        Assert.Single(matches);
        Assert.Equal(Constants.CodeSigningPublisher, matches[0].Groups["pin"].Value);
    }

    // Whole attributes, no wildcard, and nothing a certificate renewal changes: a deployed loader
    // cannot be updated. The agent and Pester tests run the comparison itself.
    [Fact]
    public void Pin_names_organization_and_country_and_nothing_else()
    {
        Assert.Matches("^O=[^,*?\"+]+, C=[A-Z]{2}$", Constants.CodeSigningPublisher);
    }

    // The agent parses a subject with its own copy of the scripts' pattern.
    [Fact]
    public void Agent_and_installer_parse_a_subject_with_the_same_pattern()
    {
        var installer = File.ReadAllText(Path.Combine(FindRepoRoot(), "scripts", "Bootstrap", "Install-AutopilotMonitor.ps1"));
        var agent = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Agent", "AutopilotMonitor.Agent.V2.Core", "Security", "PayloadCatalogVerifier.cs"));

        var inScript = Assert.Single(Regex.Matches(installer, @"\[regex\]::Matches\(\$Subject, '(?<pattern>[^']+)'\)"));
        var inAgent = Assert.Single(Regex.Matches(agent, "SubjectAttribute = new Regex\\(\\s*@\"(?<pattern>(?:[^\"]|\"\")+)\""));

        Assert.Equal(inScript.Groups["pattern"].Value, inAgent.Groups["pattern"].Value.Replace("\"\"", "\""));
    }

    [Fact]
    public void Installer_catalog_name_matches_the_constant()
    {
        var installer = File.ReadAllText(Path.Combine(FindRepoRoot(), "scripts", "Bootstrap", "Install-AutopilotMonitor.ps1"));

        var match = Regex.Match(installer, "^\\$AgentCatalogName = \"(?<name>[^\"]+)\"\\r?$", RegexOptions.Multiline);

        Assert.True(match.Success, "Install-AutopilotMonitor.ps1 no longer declares $AgentCatalogName");
        Assert.Equal(Constants.AgentPayloadCatalogFileName, match.Groups["name"].Value);
    }

    [Fact]
    public void Release_workflow_catalog_name_matches_the_constant()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "build-agent.yml"));

        var match = Regex.Match(workflow, "^\\s+PAYLOAD_CATALOG: (?<name>\\S+)\\r?$", RegexOptions.Multiline);

        Assert.True(match.Success, "build-agent.yml no longer declares PAYLOAD_CATALOG");
        Assert.Equal(Constants.AgentPayloadCatalogFileName, match.Groups["name"].Value);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AutopilotMonitor.sln")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
