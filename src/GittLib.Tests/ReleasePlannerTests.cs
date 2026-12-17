using GitT.Commands;
using Kavics.GittLib.Models;
using Kavics.GittLib.ReleasePlanning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NuGet.Versioning;

namespace GittLib.Tests;

[TestClass]
public sealed class ReleasePlannerTests
{
    private sealed class Feed : IPackageFeed
    {
        public Dictionary<string, string[]> Versions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Unreachable { get; set; }

        public Task<IReadOnlyCollection<NuGetVersion>> GetVersionsAsync(string id, CancellationToken token)
        {
            if (id == Unreachable)
                throw new HttpRequestException("Unavailable");
            var versions = Versions.GetValueOrDefault(id, []).Select(NuGetVersion.Parse).ToArray();
            return Task.FromResult<IReadOnlyCollection<NuGetVersion>>(versions);
        }
    }

    private readonly Feed _feed = new();

    private static Project Add(Repository repo, string name, string? version = "1.2.3", string? id = null)
    {
        var path = Path.Combine(repo.Path, name + ".csproj");
        var project = new Project(repo, path);
        repo.Projects.Add(project);
        if (version != null)
            project.Components.Add(new Component(id ?? name, version, PublishedVersion.Empty, path, project));
        return project;
    }

    private static void Uses(Project project, string id, string version = "1.0.0") =>
        project.Packages.Add(new Package(id, version, null, project));

    private static string WriteWorkflow(ReleasePlan plan)
    {
        using var output = new StringWriter();
        ReleasePlanWriter.Write(plan, output);
        return output.ToString().ReplaceLineEndings("\n");
    }

    [TestMethod]
    public async Task LocalWarningsProduceTasksAndOnlyDependenciesAreNamedAsBlockers()
    {
        var storage = new Repository("Storage");
        Add(storage, "Documents", "7.2");
        var security = new Repository("Security");
        Add(security, "Access", "4.3.2-alpha.5");
        Uses(Add(security, "Store", "3.2.0"), "Access", "4.3.1");
        _feed.Versions["Store"] = ["3.2.0"];
        var library = new Repository("Library");
        Uses(Add(library, "Api", "2.0.0-dev"), "Access", "4.3.1");
        Add(library, "Stable");
        _feed.Versions["Stable"] = ["1.2.3"];
        var plugin = new Repository("Plugin");
        var module = Add(plugin, "Search", "2.4.0-rc.2");
        Uses(module, "Api");
        Uses(module, "Access", "4.3.1");
        Uses(Add(library, "Dashboard", null), "Search", "2.4.0-rc.1");

        var plan = await new ReleasePlanner(_feed).PlanAsync([plugin, library, security, storage]);
        var workflow = WriteWorkflow(plan);
        Assert.StartsWith("RELEASE WORKFLOW\n", workflow);
        Assert.Contains("Stage 1  Security (2/2, 1 needs a new target), Storage (0/1, 1 unresolved)\n", workflow);
        Assert.Contains("Stage 2  Library (1/2) [BLOCKED by Security]\n", workflow);
        Assert.Contains("Stage 3  Plugin (1/1) [BLOCKED by Library, Security]\n", workflow);
        Assert.Contains("Stage 4  Library (0/2) [BLOCKED by Plugin]\n", workflow);
        Assert.AreEqual(3, workflow.Split("BLOCKED").Length - 1);
        foreach (var token in new[] { "ERROR", "STOP", "BLOCKERS", "Waiting for ", "INCOMPLETE", "COMMIT ONLY" })
            Assert.IsFalse(workflow.Contains(token), token);
        Assert.Contains("WARNING  Documents.csproj: Documents 7.2", workflow);
        Assert.Contains("Set a valid X.Y.Z version for Documents in Documents.csproj.", workflow);
        Assert.Contains("WARNING  Store 3.2.0 is already published", workflow);
        Assert.Contains("Access 4.3.1 -> 4.3.2", workflow);
        Assert.Contains("Choose an unpublished target version for Store in Store.csproj.", workflow);
        Assert.Contains("Verify prerequisite releases in the target feed\n     Security  Access 4.3.2", workflow);
        Assert.Contains("commit the reference updates in Library", workflow);
        Assert.IsFalse(workflow.Contains("Publish these packages together\n     Access"));
    }

    [TestMethod]
    public async Task WorkflowSeparatesNewTargetsFromUnverifiedPackages()
    {
        var repo = new Repository("Tools");
        Add(repo, "First", "1.2.3-rc.1");
        Add(repo, "Second", "2.3.4-dev");
        Add(repo, "Unavailable");
        Add(repo, "Ready");
        _feed.Versions["First"] = ["1.2.3"];
        _feed.Versions["Second"] = ["2.3.4"];
        _feed.Unreachable = "Unavailable";

        var workflow = WriteWorkflow(await new ReleasePlanner(_feed).PlanAsync([repo]));
        Assert.Contains("Stage 1  Tools (3/4, 2 need new targets, 1 unresolved)\n", workflow);
        Assert.IsFalse(workflow.Contains("BLOCKED"));
    }

    [TestMethod]
    public async Task WorkflowNamesPendingPrerequisitesEvenWhenTheProviderHasNoWarnings()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "Core");
        Uses(Add(b, "Client"), "Core");
        var workflow = WriteWorkflow(await new ReleasePlanner(_feed).PlanAsync([b, a]));
        Assert.Contains("Stage 1  A (1/1)\n", workflow);
        Assert.Contains("Stage 2  B (1/1) [BLOCKED by A]\n", workflow);
        Assert.IsFalse(workflow.Contains("WARNING"));
        Assert.Contains("Publish these packages together\n     Client 1.2.3", workflow);
    }

    [TestMethod]
    public async Task WorkflowShowsTheCycleAsAWarningAndDoesNotSchedulePublication()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Uses(Add(a, "One"), "Two");
        Uses(Add(b, "Two"), "One");
        var workflow = WriteWorkflow(await new ReleasePlanner(_feed).PlanAsync([b, a]));
        Assert.Contains("A (1/1) [BLOCKED by B]", workflow);
        Assert.Contains("B (1/1) [BLOCKED by A]", workflow);
        Assert.Contains("WARNING  Cycle:", workflow);
        Assert.Contains("Resolve the dependency cycle", workflow);
        Assert.IsFalse(workflow.Contains("Publish these packages"));
    }

    [TestMethod]
    [DataRow("0.0.0", "0.0.0")]
    [DataRow("1.2.3", "1.2.3")]
    [DataRow("1.2.3-rc.2", "1.2.3")]
    [DataRow("12.10.345-feature-a.7", "12.10.345")]
    [DataRow("12.10.345-belső próba", "12.10.345")]
    [DataRow("1.2.3-test+build.8", "1.2.3")]
    [DataRow("1.2", null)]
    [DataRow("1.2.3.0", null)]
    [DataRow("1.2.3.7", null)]
    [DataRow("1.2.03", null)]
    [DataRow("1.2.x-dev", null)]
    [DataRow("1.2.3-", null)]
    [DataRow("1.2.3+build.1", null)]
    [DataRow("", null)]
    public void TargetUsesOnlyTheThreeNumberCore(string local, string? expected)
    {
        Assert.AreEqual(expected, ReleasePackage.GetTarget(local)?.ToNormalizedString());
    }

    [TestMethod]
    [DataRow("1.2.3", "1.2.3", ReleaseStatus.Published)]
    [DataRow("1.2.3", "1.2.3+build.1", ReleaseStatus.Published)]
    [DataRow("1.2.3", "1.2.3.0", ReleaseStatus.Published)]
    [DataRow("1.2.3", "1.3.0", ReleaseStatus.Publish)]
    [DataRow("1.2.3-rc.2", "1.2.3-rc.2", ReleaseStatus.Publish)]
    [DataRow("1.2.3-dev", "1.2.3", ReleaseStatus.Conflict)]
    [DataRow("1.2.3", null, ReleaseStatus.Unknown)]
    [DataRow("1.2.3.7", null, ReleaseStatus.Invalid)]
    public void ChecksTheExactTarget(string local, string? published, ReleaseStatus expected)
    {
        var package = Add(new("Repo"), "Core", local).Components.Single();
        var result = ReleasePackage.Check(package, published == null ? null : [NuGetVersion.Parse(published)]);
        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    public async Task WholeRepositoryIncludesPublishedAndPendingPackagesAndBuildsInOrder()
    {
        var library = new Repository("Z");
        var consumer = new Repository("A");
        var core = Add(library, "Core", "1.3.0-rc.2", "Acme.Core");
        var ui = Add(library, "UI", "3.0.2", "Acme.UI");
        Uses(ui, "acme.core", "1.2.3");
        Add(library, "Stable");
        _feed.Versions["Stable"] = ["1.2.3", "2.0.0"];
        var bridge = Add(consumer, "Bridge", null);
        Uses(bridge, "Acme.UI", "3.0.1");
        Add(consumer, "Client", "2.0.1-dev").Dependencies.Add(bridge);

        foreach (var repos in new[] { new[] { library, consumer }, new[] { consumer, library } })
        {
            var plan = await new ReleasePlanner(_feed).PlanAsync(repos);
            Assert.IsTrue(plan.CanRelease);
            CollectionAssert.AreEqual(new[] { library, consumer }, plan.Steps.Select(s => s.Repository).ToArray());
            var first = plan.Steps[0];
            Assert.AreEqual(3, first.Packages.Count);
            Assert.AreEqual(ReleaseStatus.Published, first.Packages.Single(p => p.Id == "Stable").Status);
            Assert.AreEqual("1.3.0", first.Updates.Single().To);
            Assert.IsTrue(first.BuildOrder.IndexOf("Pack Acme.Core") < first.BuildOrder.IndexOf("Build UI.csproj"));
            Assert.Contains("Build Core.csproj", first.BuildOrder);
            Assert.AreEqual(new ReferenceUpdate(bridge.PrjPath, "Acme.UI", "3.0.1", "3.0.2"), plan.Steps[1].Updates.Single());
            Assert.AreEqual(library, plan.Steps[1].Prerequisites.Single().Key);
            Assert.AreEqual("1.3.0-rc.2", core.Components.Single().Version);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WorkflowOrdersIndependentAndDependentReleasesEvenWhenAProviderIsBlocked(bool blocked)
    {
        var client = new Repository("A-Client");
        var core = new Repository("B-Core");
        var security = new Repository("Z-Security");
        var ai = new Repository("AI");
        Add(ai, "Vision");
        Add(security, "Security", "4.3.2-alpha.5");
        Uses(Add(security, "Store", "3.2.0"), "Security", "4.3.1");
        if (blocked)
            _feed.Versions["Store"] = ["3.2.0"];
        var library = Add(core, "Core");
        Uses(library, "Security", "4.3.1");
        Uses(library, "Vision");
        Uses(Add(client, "Client"), "Core");

        var plan = await new ReleasePlanner(_feed).PlanAsync([client, security, core, ai]);
        var stages = plan.GetWorkflow().ToArray();
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3 }, stages.Select(s => s.Number).ToArray());
        CollectionAssert.AreEqual(new[] { ai, security }, stages[0].Releases.Select(s => s.Repository).ToArray());
        Assert.AreEqual(core, stages[1].Releases.Single().Repository);
        CollectionAssert.AreEquivalent(new[] { "Security 4.3.2", "Vision 1.2.3" },
            stages[1].Releases.Single().RequiredPackages.Select(p => $"{p.Id} {p.Target}").ToArray());
        Assert.AreEqual(client, stages[2].Releases.Single().Repository);
        Assert.AreEqual(blocked ? 1 : 4, plan.Steps.Count);
        Assert.AreEqual(blocked ? 3 : 0, plan.Blocked.Count);
        Assert.AreEqual(!blocked, plan.CanRelease);
    }

    [TestMethod]
    public async Task RepositoryCycleHasAWitnessAndDistinctBlockedConsumer()
    {
        var r1 = new Repository("R1");
        var r2 = new Repository("R2");
        var r3 = new Repository("R3");
        Add(r1, "Base");
        Uses(Add(r2, "Adapter"), "Base");
        Uses(Add(r1, "UI"), "Adapter");
        Uses(Add(r3, "Consumer"), "Adapter");
        var plan = await new ReleasePlanner(_feed).PlanAsync([r3, r2, r1]);
        Assert.IsEmpty(plan.Steps);
        Assert.AreEqual(3, plan.Blocked.Count);
        Assert.Contains("R1 -> R2 -> R1", plan.Blocked[0].Errors.Single());
        Assert.Contains("UI.csproj", plan.Blocked[0].Errors.Single());
        Assert.Contains("Waiting for R2", plan.Blocked[2].Errors.Single());
        var unscheduled = plan.GetWorkflow().Single();
        Assert.IsNull(unscheduled.Number);
        CollectionAssert.AreEqual(new[] { r1, r2, r3 }, unscheduled.Releases.Select(s => s.Repository).ToArray());
    }

    [TestMethod]
    public async Task ExactPinToAnAvailableVersionBreaksTheCycle()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Uses(Add(a, "One"), "Two", "[1.0.0]");
        Uses(Add(b, "Two"), "One");
        _feed.Versions["Two"] = ["1.0.0"];
        var plan = await new ReleasePlanner(_feed).PlanAsync([b, a]);
        Assert.IsTrue(plan.CanRelease);
        Assert.AreEqual(a, plan.Steps.First().Repository);
        Assert.IsEmpty(plan.Steps.First().Updates);
    }

    [TestMethod]
    public async Task InternalCycleAndUnavailablePinAreNotReleasable()
    {
        var repo = new Repository("R");
        var first = Add(repo, "First");
        var second = Add(repo, "Second");
        first.Dependencies.Add(second);
        Uses(second, "First");
        var planner = new ReleasePlanner(_feed);
        var plan = await planner.PlanAsync([repo]);
        Assert.IsTrue(plan.Blocked.Single().Errors.Any(e => e.Contains("Cycle:")));
        second.Packages.Clear();
        Uses(second, "First", "[1.0.0]");
        Assert.Contains("incompatible constraint", (await planner.PlanAsync([repo])).Blocked.Single().Errors.Single());
    }

    [TestMethod]
    public async Task OverlappingCyclesDoNotHideAnyMembers()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        var c = new Repository("C");
        var independent = new Repository("Independent");
        var root = Add(a, "Root");
        Uses(root, "Left");
        Uses(root, "Right");
        Uses(Add(b, "Left"), "Root");
        Uses(Add(c, "Right"), "Left");
        Add(independent, "Other");
        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b, c, independent]);
        Assert.AreEqual(independent, plan.Steps.Single().Repository);
        Assert.AreEqual(3, plan.Blocked.Count);
        var stages = plan.GetWorkflow().ToArray();
        Assert.AreEqual(1, stages[0].Number);
        Assert.AreEqual(independent, stages[0].Releases.Single().Repository);
        Assert.IsNull(stages[1].Number);
        Assert.AreEqual(3, stages[1].Releases.Count);
        foreach (var step in plan.Blocked)
            Assert.Contains("Cycle:", step.Errors.Single());
    }

    [TestMethod]
    public async Task PublishedProducerDoesNotSatisfyAnUnavailablePin()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "Base");
        _feed.Versions["Base"] = ["1.2.3"];
        Uses(Add(b, "Client"), "Base", "[1.0.0]");
        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b]);
        Assert.Contains("no published version satisfies", plan.Blocked.Single().Errors.Single());
    }

    [TestMethod]
    public async Task MultipleProjectsShareOneReferenceUpdateAndOnePrerequisite()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "Base");
        foreach (var project in new[] { Add(b, "Left"), Add(b, "Right") })
            project.Packages.Add(new Package("Base", "1.1.0", null, project, "Directory.Packages.props"));
        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b]);
        Assert.IsTrue(plan.CanRelease);
        var consumer = plan.Steps.Last();
        Assert.AreEqual(2, consumer.Prerequisites.Single().Value.Length);
        Assert.AreEqual("Base", consumer.RequiredPackages.Single().Id);
        Assert.AreEqual("Directory.Packages.props", consumer.Updates.Single().File);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnknownOrConflictingTargetBlocksWholeReleaseAndDownstream(bool unavailable)
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "Core", "1.2.3-rc.2");
        Add(a, "Independent");
        Uses(Add(b, "Client"), "Independent");
        _feed.Versions["Core"] = ["1.2.3"];
        if (unavailable)
            _feed.Unreachable = "Core";

        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b]);
        Assert.IsEmpty(plan.Steps);
        Assert.AreEqual(2, plan.Blocked.Count);
        Assert.AreEqual(unavailable ? ReleaseStatus.Unknown : ReleaseStatus.Conflict,
            plan.Blocked[0].Packages.Single(p => p.Id == "Core").Status);
        Assert.Contains("Waiting for A", plan.Blocked[1].Errors.Single());
    }

    [TestMethod]
    public async Task PublishedConsumerNeedsANewTargetIfPackagedContentChanges()
    {
        var repo = new Repository("A");
        Add(repo, "Core", "2.0.0-rc.1");
        Uses(Add(repo, "UI"), "Core", "1.5.0");
        _feed.Versions["UI"] = ["1.2.3"];
        var plan = await new ReleasePlanner(_feed).PlanAsync([repo]);
        var error = plan.Blocked.Single().Errors.Single();
        Assert.Contains("UI 1.2.3 is already published", error);
        Assert.Contains("Choose an unpublished target version for UI in UI.csproj.", WriteWorkflow(plan));
        Assert.Contains("Core 1.5.0 -> 2.0.0 (UI.csproj)", error);
    }

    [TestMethod]
    public async Task PublishedConsumerListsDirectAndIndirectProjectTargetsOnce()
    {
        var repo = new Repository("A");
        var client = Add(repo, "Client", "1.1.1", "Acme.GrpcClient");
        var common = Add(repo, "Common", "7.7.0-alpha-1.3", "Acme.Common");
        var server = Add(repo, "Server", "1.6.0-alpha-1.1", "Acme.Server");
        var core = Add(repo, "Core", "7.6.0", "Acme.Core");
        _feed.Versions["Acme.GrpcClient"] = ["1.1.1"];

        static void Reference(Project from, Project to)
        {
            from.Dependencies.Add(to);
            from.PackagedProjectReferences.Add(to.PrjPath);
        }

        Reference(client, server);
        Reference(client, common);
        Reference(server, common);
        Reference(server, core);
        var plan = await new ReleasePlanner(_feed).PlanAsync([repo]);
        var lines = plan.Blocked.Single().Errors.Single().Split(Environment.NewLine);
        Assert.Contains("Acme.GrpcClient 1.1.1 is already published", lines[0]);
        Assert.AreEqual(4, lines.Length);
        Assert.AreEqual("Direct    Acme.Common 7.7.0 (ProjectReference, local 7.7.0-alpha-1.3)", lines[1]);
        Assert.AreEqual("Direct    Acme.Server 1.6.0 (ProjectReference, local 1.6.0-alpha-1.1)", lines[2]);
        Assert.AreEqual("Indirect  Acme.Core 7.6.0 (ProjectReference)", lines[3]);
    }

    [TestMethod]
    public async Task PublishedConsumerReportsChangesThroughANonPackagedProject()
    {
        var repo = new Repository("A");
        var bridge = Add(repo, "Bridge", null);
        Add(repo, "Client", "3.2.1").Dependencies.Add(bridge);
        Add(repo, "Core", "2.0.0");
        Uses(bridge, "Core", "1.4.0");
        _feed.Versions["Client"] = ["3.2.1"];

        var plan = await new ReleasePlanner(_feed).PlanAsync([repo]);
        var error = plan.Blocked.Single().Errors.Single();
        Assert.Contains("Client 3.2.1 is already published", error);
        Assert.Contains("Indirect  Core 1.4.0 -> 2.0.0 (Bridge.csproj)", error);
    }

    [TestMethod]
    public async Task NuspecDependencyChangeOnlyAffectsItsOwnPublishedPackage()
    {
        var repo = new Repository("A");
        Add(repo, "Core", "2.3.0");
        var project = Add(repo, "Sibling");
        var path = Path.Combine(repo.Path, "Client.nuspec");
        var client = new Component("Client", "3.0.1", PublishedVersion.Empty, path, project);
        project.Components.Add(client);
        client.Dependencies.Add(new Package("Core", "2.2.0", null, project, path));
        _feed.Versions["Client"] = ["3.0.1"];
        _feed.Versions["Sibling"] = ["1.2.3"];

        var plan = await new ReleasePlanner(_feed).PlanAsync([repo]);
        var error = plan.Blocked.Single().Errors.Single();
        Assert.Contains("Client 3.0.1 is already published", error);
        Assert.Contains("Core 2.2.0 -> 2.3.0 (Client.nuspec)", error);
    }

    [TestMethod]
    public async Task AConsumerOutsideTheReleaseBuildGetsACommitAfterTheDownstreamRelease()
    {
        var host = new Repository("Host");
        var provider = new Repository("Extensions");
        Add(host, "Contracts");
        var app = Add(host, "Dashboard", null);
        Uses(app, "plugin", "2.0.0-rc.3");
        Uses(Add(provider, "Module", "2.0.0-beta.1", "Plugin"), "Contracts");

        var plan = await new ReleasePlanner(_feed).PlanAsync([provider, host]);
        Assert.IsTrue(plan.CanRelease);
        CollectionAssert.AreEqual(new[] { host, provider }, plan.Steps.Select(s => s.Repository).ToArray());
        Assert.IsEmpty(plan.Steps[0].Updates);
        Assert.IsEmpty(plan.Steps[0].Prerequisites);
        Assert.IsEmpty(plan.OtherConsumers);
        var stages = plan.GetWorkflow().ToArray();
        Assert.AreEqual(3, stages.Length);
        Assert.AreEqual(3, stages[2].Number);
        Assert.IsEmpty(stages[2].Releases);
        var commit = stages[2].Commits.Single();
        Assert.AreEqual(host, commit.Repository);
        Assert.IsFalse(commit.IsBlocked);
        Assert.AreEqual(app.PrjPath, commit.Projects.Single());
        Assert.AreEqual(new CommitUpdate(provider, "Plugin", "2.0.0-rc.3", "2.0.0", app.PrjPath),
            commit.Updates.Single());
        Assert.AreEqual("2.0.0-rc.3", app.Packages.Single().Version);
    }

    [TestMethod]
    public async Task FollowUpGroupsTransitiveProvidersAndSharedFilesWithoutDowngradesOrPinChanges()
    {
        var host = new Repository("Z");
        var intermediate = new Repository("Y");
        var provider = new Repository("X");
        Add(host, "Contracts");
        Uses(Add(intermediate, "Library"), "Contracts");
        Uses(Add(provider, "Plugin"), "Library");
        var client = Add(host, "Client", null);
        var tool = Add(host, "Tool", null);
        foreach (var project in new[] { tool, client })
            project.Packages.Add(new Package("Plugin", "1.1.0", null, project, "Directory.Packages.props"));
        Uses(tool, "Library");
        foreach (var version in new[] { "1.2.3", "2.0.0", "[1.0.0]", "[1.0,2.0)", "1.*" })
            Uses(Add(host, "Fixed" + version, null), "Plugin", version);

        var plan = await new ReleasePlanner(_feed).PlanAsync([provider, host, intermediate]);
        var stage = plan.GetWorkflow().Last();
        Assert.AreEqual(4, stage.Number);
        var commit = stage.Commits.Single();
        CollectionAssert.AreEqual(new[] { client.PrjPath, tool.PrjPath }, commit.Projects.ToArray());
        Assert.AreEqual(2, commit.Updates.Count);
        Assert.AreEqual("Directory.Packages.props", commit.Updates.Single(u => u.Provider == provider).File);
        Assert.AreEqual("Library", commit.Updates.Single(u => u.Provider == intermediate).Id);
    }

    [TestMethod]
    public async Task BlockedProviderPreviewsTheCommitUntilANewTargetIsKnown()
    {
        var host = new Repository("Host");
        var provider = new Repository("Provider");
        Add(host, "Api");
        Uses(Add(provider, "Engine", "7.6.0-dev"), "Api");
        var adapter = Add(provider, "Adapter", "1.1.1");
        Uses(adapter, "Engine", "7.5.0");
        _feed.Versions["Adapter"] = ["1.1.1"];
        var app = Add(host, "App", null);
        Uses(app, "Adapter", "1.2.0-alpha.5");
        Uses(app, "Engine", "7.6.0-alpha.5");

        var planner = new ReleasePlanner(_feed);
        var plan = await planner.PlanAsync([host, provider]);
        Assert.AreEqual(host, plan.Steps.Single().Repository);
        Assert.AreEqual(provider, plan.Blocked.Single().Repository);
        var preview = plan.GetWorkflow().Last().Commits.Single();
        Assert.IsTrue(preview.IsBlocked);
        Assert.IsNull(preview.Updates.Single(u => u.Id == "Adapter").To);
        Assert.AreEqual("7.6.0", preview.Updates.Single(u => u.Id == "Engine").To);

        adapter.Components.Clear();
        adapter.Components.Add(new Component("Adapter", "1.2.0-rc.1", PublishedVersion.Empty, adapter.PrjPath, adapter));
        var commit = (await planner.PlanAsync([host, provider])).FollowUpCommits.Single();
        Assert.IsFalse(commit.IsBlocked);
        Assert.AreEqual("1.2.0", commit.Updates.Single(u => u.Id == "Adapter").To);
    }

    [TestMethod]
    public async Task ARequiredBuildProjectStillCreatesARealCycle()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        var bridge = Add(a, "Bridge", null);
        Add(a, "Core").Dependencies.Add(bridge);
        Uses(bridge, "Plugin");
        Uses(Add(b, "Plugin"), "Core");
        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b]);
        Assert.AreEqual(2, plan.Blocked.Count);
        Assert.IsEmpty(plan.FollowUpCommits);
        Assert.IsNull(plan.GetWorkflow().Single().Number);
    }

    [TestMethod]
    public async Task OtherConsumersAreReportedWithoutCreatingReleases()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "Core");
        Uses(Add(b, "Client", null), "Core");
        var planner = new ReleasePlanner(_feed);
        var plan = await planner.PlanAsync([b, a]);
        Assert.AreEqual(a, plan.Steps.Single().Repository);
        Assert.AreEqual("1.2.3", plan.OtherConsumers.Single().To);
        _feed.Versions["Core"] = ["1.2.3"];
        plan = await planner.PlanAsync([a, b]);
        Assert.IsTrue(plan.CanRelease);
        Assert.IsEmpty(plan.Steps);
        Assert.IsEmpty(plan.GetWorkflow());
        Assert.IsEmpty(plan.OtherConsumers);
    }

    [TestMethod]
    public async Task DuplicateIdsIdentifyBothDefinitions()
    {
        var a = new Repository("A");
        var b = new Repository("B");
        Add(a, "First", id: "Duplicate");
        Add(b, "Second", id: "duplicate");
        var plan = await new ReleasePlanner(_feed).PlanAsync([a, b]);
        Assert.AreEqual(2, plan.Blocked.Count);
        foreach (var step in plan.Blocked)
        {
            Assert.Contains("First.csproj", step.Errors.Single());
            Assert.Contains("Second.csproj", step.Errors.Single());
        }
    }
}
