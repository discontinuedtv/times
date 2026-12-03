using System.Text.RegularExpressions;

namespace Times.Tests;

/// <summary>
/// 527: <c>.github/workflows/pull-request.yml</c>, read through <see cref="WorkflowYaml"/> and compared with
/// <c>release.yml</c>: the trigger, the permissions, the one fixed-name <c>PR tests</c> job, its steps, the
/// absence of secrets and the SHA pins; plus the CLAUDE.md and README notes.
/// </summary>
public sealed class PullRequestWorkflowTests
{
    private const string CheckName = "PR tests";

    private static readonly Regex PinnedUses = new Regex(@"^([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)@[0-9a-f]{40}$");

    private static readonly string RepoRoot = ToolPackagingTests.FindRepoRoot();

    // AC-1: only pull_request, with exactly the four types and the two base branches, no path filters.
    [Fact]
    public void Trigger_IsOnlyAPullRequestIntoDevelopOrMain()
    {
        YamlMapping on = Map(Root()["on"]);
        Assert.Equal(["pull_request"], on.Keys);

        YamlMapping pullRequest = Map(on["pull_request"]);
        Assert.Equal(["types", "branches"], pullRequest.Keys);
        List<string> types = Strings(pullRequest["types"]);
        Assert.Equal(4, types.Count);
        Assert.Contains("opened", types);
        Assert.Contains("synchronize", types);
        Assert.Contains("reopened", types);
        Assert.Contains("ready_for_review", types);
        Assert.DoesNotContain("closed", types);
        Assert.Equal(["develop", "main"], Strings(pullRequest["branches"]));
    }

    // AC-1: a required check must always report, so there is no path filter.
    [Fact]
    public void Trigger_HasNoPathFilters()
    {
        YamlMapping pullRequest = Map(Map(Root()["on"])["pull_request"]);

        Assert.False(pullRequest.ContainsKey("paths"));
        Assert.False(pullRequest.ContainsKey("paths-ignore"));
        Assert.DoesNotContain("paths", Text(), StringComparison.Ordinal);
    }

    // AC-1: no forbidden trigger in the YAML; the header comment may name them, but never writes "push:".
    [Fact]
    public void Trigger_UsesNoPullRequestTargetWorkflowRunOrPush()
    {
        string code = WithoutComments(Text());

        Assert.DoesNotContain("pull_request_target", code, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow_run", code, StringComparison.Ordinal);
        Assert.DoesNotContain("push:", Text(), StringComparison.Ordinal);
        Assert.False(Map(Root()["on"]).ContainsKey("push"));
    }

    // Scope: the workflow's name, and one run per pull request at a time.
    [Fact]
    public void Workflow_IsNamedAndCancelsOlderRunsOfTheSamePullRequest()
    {
        YamlMapping root = Root();

        Assert.Equal(["name", "on", "permissions", "concurrency", "jobs"], root.Keys);
        Assert.Equal("Pull request", Scalar(root["name"]));
        YamlMapping concurrency = Map(root["concurrency"]);
        Assert.Equal(["group", "cancel-in-progress"], concurrency.Keys);
        Assert.Equal("pull-request-${{ github.event.pull_request.number }}", Scalar(concurrency["group"]));
        Assert.Equal("true", Scalar(concurrency["cancel-in-progress"]));
    }

    // AC-2: nothing granted at the top, one job, and that job reads contents only.
    [Fact]
    public void Permissions_AreEmptyAtTheTopAndContentsReadForTheOneJob()
    {
        YamlMapping root = Root();

        Assert.Empty(Map(root["permissions"]).Entries);
        Assert.Contains("\npermissions: {}\n", Text(), StringComparison.Ordinal);
        YamlMapping jobs = Map(root["jobs"]);
        Assert.Single(jobs.Entries);
        YamlMapping permissions = Map(Job()["permissions"]);
        Assert.Equal(["contents"], permissions.Keys);
        Assert.Equal("read", Scalar(permissions["contents"]));
    }

    // AC-2: no permissions value anywhere in the workflow grants write.
    [Fact]
    public void Permissions_NeverGrantWrite()
    {
        List<YamlNode> found = [];
        CollectPermissions(Root(), found);

        Assert.Equal(2, found.Count);
        foreach (YamlNode permissions in found)
        {
            Assert.DoesNotContain("write", string.Join("\n", ScalarsBelow(permissions)), StringComparison.Ordinal);
        }
    }

    // AC-3: the fixed check name, no matrix and no if:, on the same runner as release.yml.
    [Fact]
    public void Job_HasTheFixedNameNoMatrixNoIfAndReleaseYmlsRunner()
    {
        YamlMapping job = Job();

        Assert.Equal(CheckName, Scalar(job["name"]));
        Assert.DoesNotContain("${{", Scalar(job["name"]), StringComparison.Ordinal);
        Assert.False(job.ContainsKey("strategy"));
        Assert.False(job.ContainsKey("if"));
        Assert.Equal(["name", "runs-on", "permissions", "steps"], job.Keys);
        Assert.Equal(Scalar(ReleaseJob()["runs-on"]), Scalar(job["runs-on"]));
        Assert.Equal("ubuntu-latest", Scalar(job["runs-on"]));
    }

    // AC-4: checkout, set up .NET and test, in that order, matching release.yml.
    [Fact]
    public void Steps_AreCheckoutSetupDotnetAndTest_InThatOrder()
    {
        List<YamlMapping> steps = Steps(Job());

        Assert.Equal(3, steps.Count);
        Assert.StartsWith("actions/checkout@", Scalar(steps[0]["uses"]), StringComparison.Ordinal);
        Assert.StartsWith("actions/setup-dotnet@", Scalar(steps[1]["uses"]), StringComparison.Ordinal);
        Assert.False(steps[2].ContainsKey("uses"));
        Assert.True(steps[2].ContainsKey("run"));
    }

    // AC-4: the test command and the .NET version are release.yml's.
    [Fact]
    public void Steps_RunReleaseYmlsTestCommandOnReleaseYmlsDotnet()
    {
        List<YamlMapping> steps = Steps(Job());
        List<YamlMapping> release = Steps(ReleaseJob());
        YamlMapping releaseTest = Assert.Single(release, step => Scalar(step["name"]) == "Test");
        YamlMapping releaseSetup = Assert.Single(release, step => UsesAction(step, "actions/setup-dotnet"));

        Assert.Equal(Scalar(releaseTest["run"]), Scalar(steps[2]["run"]));
        Assert.Equal("dotnet test -c Release", Scalar(steps[2]["run"]));
        Assert.Equal(
            Scalar(Map(releaseSetup["with"])["dotnet-version"]),
            Scalar(Map(steps[1]["with"])["dotnet-version"]));
    }

    // AC-5: the checkout keeps no credentials and takes the default ref.
    [Fact]
    public void Checkout_KeepsNoCredentialsAndUsesTheDefaultRef()
    {
        YamlMapping with = Map(Steps(Job())[0]["with"]);

        Assert.Equal("false", Scalar(with["persist-credentials"]));
        Assert.False(with.ContainsKey("ref"));
    }

    // AC-5: no secret or token anywhere, and no PR field inside a run: script.
    [Fact]
    public void Workflow_UsesNoSecretsAndPutsNoPullRequestFieldIntoAShell()
    {
        string text = Text();

        Assert.DoesNotContain("secrets.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("github.token", text, StringComparison.Ordinal);
        List<string> scripts = Steps(Job()).Where(step => step.ContainsKey("run")).Select(step => Scalar(step["run"])).ToList();
        Assert.NotEmpty(scripts);
        foreach (string script in scripts)
        {
            Assert.DoesNotContain("github.event.pull_request.", script, StringComparison.Ordinal);
            Assert.DoesNotContain("${{", script, StringComparison.Ordinal);
        }
    }

    // AC-6: every action is pinned to a full commit SHA with a tag comment, the same SHA as in release.yml.
    [Fact]
    public void Actions_ArePinnedToReleaseYmlsShas()
    {
        List<YamlMapping> release = Steps(ReleaseJob());
        List<YamlScalar> uses = Steps(Job()).Where(step => step.ContainsKey("uses"))
            .Select(step => Assert.IsType<YamlScalar>(step["uses"])).ToList();

        Assert.Equal(2, uses.Count);
        foreach (YamlScalar use in uses)
        {
            Match match = PinnedUses.Match(use.Value);
            Assert.True(match.Success, "not pinned to a 40-hex SHA: " + use.Value);
            Assert.NotNull(use.Comment);
            Assert.StartsWith("v", use.Comment, StringComparison.Ordinal);
            YamlScalar theirs = Assert.IsType<YamlScalar>(
                Assert.Single(release, step => UsesAction(step, match.Groups[1].Value))["uses"]);
            Assert.Equal(theirs.Value, use.Value);
            Assert.Equal(theirs.Comment, use.Comment);
        }
    }

    // AC-8: the conventions and the README name the workflow and its check.
    [Theory]
    [InlineData("CLAUDE.md")]
    [InlineData("README.md")]
    public void Docs_NameTheWorkflowAndItsCheck(string file)
    {
        string text = File.ReadAllText(Path.Combine(RepoRoot, file));

        Assert.Contains("pull-request.yml", text, StringComparison.Ordinal);
        Assert.Contains(CheckName, text, StringComparison.Ordinal);
    }

    private static string WorkflowText(string file)
    {
        return File.ReadAllText(Path.Combine(RepoRoot, ".github", "workflows", file)).ReplaceLineEndings("\n");
    }

    private static string Text() => WorkflowText("pull-request.yml");

    private static YamlMapping Root() => Map(WorkflowYaml.Parse(Text()));

    private static YamlMapping Job() => Map(Assert.Single(Map(Root()["jobs"]).Entries).Value);

    private static YamlMapping ReleaseJob() => Map(Map(Map(WorkflowYaml.Parse(WorkflowText("release.yml")))["jobs"])["release"]);

    private static List<YamlMapping> Steps(YamlMapping job) => Assert.IsType<YamlSequence>(job["steps"]).Items.Select(Map).ToList();

    private static bool UsesAction(YamlMapping step, string action)
    {
        return step.ContainsKey("uses") && Scalar(step["uses"]).StartsWith(action + "@", StringComparison.Ordinal);
    }

    /// <summary>The workflow without full-line comments, so the header may name what the YAML never uses.</summary>
    private static string WithoutComments(string text)
    {
        return string.Join("\n", text.Split('\n').Where(line => !line.TrimStart(' ').StartsWith('#')));
    }

    /// <summary>Every value under a <c>permissions</c> key, at any depth.</summary>
    private static void CollectPermissions(YamlNode node, List<YamlNode> found)
    {
        if (node is YamlMapping mapping)
        {
            foreach (KeyValuePair<string, YamlNode> entry in mapping.Entries)
            {
                if (entry.Key == "permissions")
                {
                    found.Add(entry.Value);
                }

                CollectPermissions(entry.Value, found);
            }
        }
        else if (node is YamlSequence sequence)
        {
            foreach (YamlNode item in sequence.Items)
            {
                CollectPermissions(item, found);
            }
        }
    }

    private static IEnumerable<string> ScalarsBelow(YamlNode node)
    {
        return node switch
        {
            YamlScalar scalar => [scalar.Value],
            YamlMapping mapping => mapping.Entries.SelectMany(entry => ScalarsBelow(entry.Value)),
            YamlSequence sequence => sequence.Items.SelectMany(ScalarsBelow),
            _ => [],
        };
    }

    private static YamlMapping Map(YamlNode node) => Assert.IsType<YamlMapping>(node);

    private static string Scalar(YamlNode node) => Assert.IsType<YamlScalar>(node).Value;

    private static List<string> Strings(YamlNode node) => Assert.IsType<YamlSequence>(node).Items.Select(Scalar).ToList();
}
