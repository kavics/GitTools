using Kavics.GittLib.Models;
using NuGet.Versioning;

namespace Kavics.GittLib.ReleasePlanning;

public sealed class ReleasePlanner(IPackageFeed feed)
{
    public async Task<ReleasePlan> PlanAsync(IEnumerable<Repository> repositories, CancellationToken token = default)
    {
        var repos = repositories.OrderBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Path, StringComparer.Ordinal).ToArray();
        var components = repos.SelectMany(r => r.Projects).SelectMany(p => p.Components).ToArray();
        var groups = components.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var versions = await LoadVersionsAsync(groups.Where(g => g.Count() == 1).Select(g => g.Single()), token);
        var packages = components.ToDictionary(c => c, c => ReleasePackage.Check(c, versions.GetValueOrDefault(c.Id)));
        var producers = new Dictionary<string, ReleasePackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (group.Count() > 1)
            {
                var files = string.Join(", ", group.Select(c => c.Path).Order(StringComparer.Ordinal));
                foreach (var component in group)
                    packages[component] = packages[component] with
                    {
                        Status = ReleaseStatus.Invalid, Problem = $"Ambiguous package {group.Key}: {files}"
                    };
            }
            producers.Add(group.Key, packages[group.First()]);
        }

        var releases = new Dictionary<Repository, RepositoryRelease>();
        var graph = new DependencyGraph<Repository>(r => r.Name);
        foreach (var repo in repos)
        {
            var items = repo.Projects.SelectMany(p => p.Components).Select(c => packages[c])
                .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            var step = new RepositoryRelease(repo, items);
            foreach (var project in repo.Projects)
                foreach (var error in project.DiscoveryErrors)
                    step.Errors.Add($"{project.PrjPath}: {error}");
            foreach (var item in items.Where(i => i.Problem != null))
                step.Errors.Add($"{item.Location}: {item.Id} {item.Component.Version}: {item.Problem}");
            if (step.Errors.Count == 0 && items.All(i => i.Status == ReleaseStatus.Published))
                continue;
            graph.Add(repo);
            releases.Add(repo, step);
        }

        foreach (var step in releases.Values)
        {
            PlanBuild(step, graph, producers, versions);
            foreach (var dep in graph.Prerequisites(step.Repository))
                step.Prerequisites.Add(dep, graph.Reasons(step.Repository, dep).ToArray());
        }

        var blocked = releases.Values.Where(s => s.Errors.Count > 0).Select(s => s.Repository).ToHashSet();
        var order = graph.Sort(blocked, (repo, error) => releases[repo].Errors.Add(error),
            (repo, dependency) => releases[repo].Errors.Add($"Waiting for {dependency.Name}."));

        // Do not turn the availability of an upgrade into a new release of every consumer.
        var followUp = repos.Where(r => !releases.ContainsKey(r)).SelectMany(r => r.Projects)
            .SelectMany(p => p.Packages.Concat(p.Components.SelectMany(c => c.Dependencies)))
            .Where(p => producers.TryGetValue(p.Id, out var item) && item.Status == ReleaseStatus.Publish &&
                        !blocked.Contains(item.Component.Project.Repository) &&
                        NuGetVersion.TryParse(p.Version, out var current) && current < item.Target!)
            .Select(p => new ReferenceUpdate(p.SourcePath, p.Id, p.Version, producers[p.Id].Target!.ToNormalizedString()))
            .Distinct().OrderBy(u => u.File, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal).ToArray();
        return new ReleasePlan(order.Select(r => releases[r]).ToArray(),
            repos.Where(blocked.Contains).Select(r => releases[r]).ToArray(), followUp)
        {
            FollowUpCommits = PlanFollowUpCommits(releases, graph, producers, blocked).ToArray()
        };
    }

    // A project outside the package build can consume a downstream release without
    // making that release a prerequisite of its own repository's packages.
    private static IEnumerable<FollowUpCommit> PlanFollowUpCommits(
        Dictionary<Repository, RepositoryRelease> releases, DependencyGraph<Repository> graph,
        Dictionary<string, ReleasePackage> producers, HashSet<Repository> blocked)
    {
        var upstream = releases.Keys.ToDictionary(r => r, r => graph.TransitivePrerequisites(r).ToHashSet());
        var buildProjects = releases.Values.SelectMany(s => s.BuildProjects).ToHashSet();
        var planned = releases.Values.SelectMany(s => s.Updates).ToHashSet();
        foreach (var repo in releases.Keys)
        {
            var updates = new HashSet<CommitUpdate>();
            var projects = new SortedSet<string>(StringComparer.Ordinal);
            var consumers = repo.Projects.Where(p => !buildProjects.Contains(p));
            foreach (var reference in consumers.SelectMany(p => p.Packages))
            {
                if (!producers.TryGetValue(reference.Id, out var package) ||
                    !NuGetVersion.TryParse(reference.Version, out var current))
                    continue;
                var provider = package.Component.Project.Repository;
                if (!upstream.TryGetValue(provider, out var prerequisites) || !prerequisites.Contains(repo))
                    continue;

                // A published package whose contents will change needs an explicit new
                // target. Never substitute its old published version for that decision.
                string? target = null;
                if (!releases[provider].NeedsNewTarget.Contains(package))
                {
                    if (package.Status != ReleaseStatus.Publish || current >= package.Target!)
                        continue;
                    target = package.Target!.ToNormalizedString();
                    if (planned.Contains(new ReferenceUpdate(reference.SourcePath, package.Id, reference.Version, target)))
                        continue;
                }
                updates.Add(new(provider, package.Id, reference.Version, target, reference.SourcePath));
                projects.Add(reference.Project.PrjPath);
            }

            if (updates.Count == 0)
                continue;
            var ordered = updates.OrderBy(u => u.Provider.Name, StringComparer.Ordinal)
                .ThenBy(u => u.Id, StringComparer.Ordinal).ThenBy(u => u.From, StringComparer.Ordinal)
                .ThenBy(u => u.File, StringComparer.Ordinal).ToArray();
            yield return new FollowUpCommit(repo, ordered, projects.ToArray(),
                blocked.Contains(repo) || ordered.Any(u => blocked.Contains(u.Provider) || u.To == null));
        }
    }

    private async Task<Dictionary<string, IReadOnlyCollection<NuGetVersion>>> LoadVersionsAsync(
        IEnumerable<Component> components, CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlyCollection<NuGetVersion>>(StringComparer.OrdinalIgnoreCase);
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 };
        await Parallel.ForEachAsync(components, options, async (component, ct) =>
        {
            if (ReleasePackage.GetTarget(component.Version) == null)
                return;
            try
            {
                var versions = await feed.GetVersionsAsync(component.Id, ct);
                lock (result)
                    result.Add(component.Id, versions);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is NuGet.Protocol.Core.Types.NuGetProtocolException or NuGet.Configuration.NuGetConfigurationException
                    or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException
                    or TimeoutException)
            {
                // A failed lookup deliberately leaves the state unknown, never "unpublished".
            }
        });
        return result;
    }

    private static void PlanBuild(RepositoryRelease step, DependencyGraph<Repository> graph,
        Dictionary<string, ReleasePackage> producers, Dictionary<string, IReadOnlyCollection<NuGetVersion>> versions)
    {
        var repo = step.Repository;
        var build = new DependencyGraph<string>(name => name);
        var changes = new List<DependencyChange>();
        foreach (var item in step.Packages)
        {
            var project = item.Component.Project;
            // Only package producers start a release build. Follow their project references
            // through non-packaged libraries, without scheduling unrelated apps and tests.
            Visit(project);
            if (item.Status == ReleaseStatus.Publish)
                build.Require(Pack(item), Build(project), item.Location);
            foreach (var reference in item.Component.Dependencies)
                UsePackage(reference, Pack(item), item);
        }

        ReportPublishedConsumers(step, changes);
        step.BuildOrder = build.Sort(new(), (node, error) => step.Errors.Add($"{node}: {error}"));

        string Build(Project project) =>
            (project.PrjPath.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) ? "Prepare " : "Build ") +
            Path.GetRelativePath(repo.Path, project.PrjPath);
        static string Pack(ReleasePackage package) => "Pack " + package.Id;

        void RequirePackage(ReleasePackage package, string reason)
        {
            step.RequiredPackages.Add(package);
            graph.Require(repo, package.Component.Project.Repository, reason);
        }

        void Visit(Project project)
        {
            if (!step.BuildProjects.Add(project))
                return;
            foreach (var error in project.ReferenceErrors)
                step.Errors.Add($"{project.PrjPath}: {error}");
            if (project.Repository != repo)
                foreach (var error in project.DiscoveryErrors)
                    step.Errors.Add($"{project.PrjPath}: {error}");
            var node = Build(project);
            build.Add(node);
            foreach (var dep in project.Dependencies)
            {
                build.Require(node, Build(dep), project.PrjPath);
                Visit(dep);
                // A public SDK project reference is also emitted as a package dependency.
                // Private or source-only references affect build order alone.
                if (project.Repository != repo || !project.PackagedProjectReferences.Contains(dep.PrjPath))
                    continue;
                foreach (var package in dep.Components.Where(c => c.Path == dep.PrjPath))
                {
                    var target = producers[package.Id];
                    if (target.Status == ReleaseStatus.Published)
                        continue;
                    // A ProjectReference has no version pin. The local version is not
                    // necessarily the one required by the previously published package.
                    var version = target.Target?.ToNormalizedString() ?? "(invalid target)";
                    var local = version == package.Version ? "" : $", local {package.Version}";
                    changes.Add(new(project, null, $"{package.Id} {version} (ProjectReference{local})"));
                    if (dep.Repository != repo)
                        RequirePackage(target, $"{Path.GetRelativePath(repo.Path, project.PrjPath)} packs a reference to {package.Id} {target.Target}");
                }
            }
            foreach (var reference in project.Packages)
                UsePackage(reference, node, null);
        }

        void UsePackage(Package reference, string node, ReleasePackage? owner)
        {
            if (!producers.TryGetValue(reference.Id, out var item))
                return;
            var target = item.Target;
            var file = Path.GetRelativePath(repo.Path, reference.SourcePath);
            var consumer = Path.GetRelativePath(repo.Path, reference.Project.PrjPath);
            var reason = $"{consumer} needs {item.Id} {target}" + (consumer == file ? "" : $" via {file}");
            var provider = item.Component.Project.Repository;
            var available = versions.GetValueOrDefault(item.Id);
            var simple = NuGetVersion.TryParse(reference.Version, out var current);
            if (!VersionRange.TryParse(reference.Version, out var range))
            {
                step.Errors.Add($"{reason}, missing or invalid constraint '{reference.Version}'.");
                return;
            }

            // A pin or explicit range can use an existing version without waiting for this release.
            if (available != null && (!simple || item.Status == ReleaseStatus.Published) &&
                range.FindBestMatch(available) != null)
                return;

            if (item.Status == ReleaseStatus.Published)
            {
                step.Errors.Add($"{reason}, no published version satisfies {reference.Version}.");
                return;
            }
            if (item.Status != ReleaseStatus.Publish || target == null || available == null)
            {
                if (provider != repo)
                    RequirePackage(item, reason);
                step.Errors.Add($"Unresolved dependency: {reason}");
                return;
            }

            if (simple && current != null)
            {
                if (current > target)
                {
                    if (range.FindBestMatch(available) == null)
                        step.Errors.Add($"{reason}, but the requested version {current} is newer.");
                    return;
                }
                if (current != target)
                {
                    var update = new ReferenceUpdate(reference.SourcePath, item.Id, reference.Version, target.ToNormalizedString());
                    step.Updates.Add(update);
                    changes.Add(new(reference.Project, owner, $"{update.Id} {update.From} -> {update.To} ({file})"));
                }
            }
            else if (range.FindBestMatch([target]) == null)
            {
                step.Errors.Add($"{reason}, incompatible constraint {reference.Version}.");
                return;
            }

            if (provider == repo)
            {
                var stage = $"Stage {item.Id} {target} in a local feed";
                build.Require(stage, Pack(item), reason);
                build.Require(node, stage, reason);
            }
            else
                RequirePackage(item, reason);
        }
    }

    // A nuspec dependency belongs only to its package. Project changes also affect
    // packages that include the project indirectly through ProjectReference.
    private sealed record DependencyChange(Project Project, ReleasePackage? Owner, string Description);

    private static void ReportPublishedConsumers(RepositoryRelease step, List<DependencyChange> changes)
    {
        if (changes.Count == 0)
            return;

        var byProject = changes.ToLookup(c => c.Project);
        foreach (var item in step.Packages.Where(p => p.Status == ReleaseStatus.Published))
        {
            var seen = new HashSet<Project>();
            var direct = new SortedSet<string>(StringComparer.Ordinal);
            var indirect = new SortedSet<string>(StringComparer.Ordinal);
            Collect(item.Component.Project);
            if (direct.Count == 0 && indirect.Count == 0)
                continue;

            step.NeedsNewTarget.Add(item);
            indirect.ExceptWith(direct);
            var details = direct.Select(d => $"Direct    {d}").Concat(indirect.Select(d => $"Indirect  {d}"));
            step.Errors.Add($"{item.Id} {item.Component.Version} is already published. Set a new target in {item.Location} for the changed dependencies." +
                Environment.NewLine + string.Join(Environment.NewLine, details));

            void Collect(Project project)
            {
                if (!seen.Add(project))
                    return;
                var reasons = project == item.Component.Project ? direct : indirect;
                foreach (var change in byProject[project])
                    if (change.Owner == null || change.Owner == item)
                        reasons.Add(change.Description);
                foreach (var dependency in project.Dependencies)
                    Collect(dependency);
            }
        }
    }
}
