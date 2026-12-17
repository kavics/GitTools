using Kavics.GittLib.Models;

namespace Kavics.GittLib.ReleasePlanning;

public sealed record ReferenceUpdate(string File, string Id, string From, string To);

public sealed record CommitUpdate(Repository Provider, string Id, string From, string? To, string File);

public sealed record FollowUpCommit(Repository Repository, IReadOnlyList<CommitUpdate> Updates,
    IReadOnlyList<string> Projects, bool IsBlocked);

public sealed record ReleaseStage(int? Number, IReadOnlyList<RepositoryRelease> Releases)
{
    public IReadOnlyList<FollowUpCommit> Commits { get; init; } = [];
}

public sealed class RepositoryRelease(Repository repository, IReadOnlyList<ReleasePackage> packages)
{
    public Repository Repository { get; } = repository;
    public IReadOnlyList<ReleasePackage> Packages { get; } = packages;
    public List<string> BuildOrder { get; internal set; } = new();
    public Dictionary<Repository, string[]> Prerequisites { get; } = new();
    public HashSet<ReleasePackage> RequiredPackages { get; } = new();
    public HashSet<ReferenceUpdate> Updates { get; } = new();
    public HashSet<string> Warnings { get; } = new();
    public HashSet<Repository> WaitingFor { get; } = new();

    // Keep the combined readiness diagnostics available to existing planner callers.
    public IReadOnlyCollection<string> Errors => Warnings
        .Concat(WaitingFor.Select(r => $"Waiting for {r.Name}.")).ToArray();
    internal HashSet<Project> BuildProjects { get; } = new();
    public HashSet<ReleasePackage> NeedsNewTarget { get; } = new();
}

public sealed record ReleasePlan(IReadOnlyList<RepositoryRelease> Steps,
    IReadOnlyList<RepositoryRelease> Blocked, IReadOnlyList<ReferenceUpdate> OtherConsumers)
{
    public bool CanRelease => Blocked.Count == 0;
    public IReadOnlyList<FollowUpCommit> FollowUpCommits { get; init; } = [];

    // Include blocked releases in the dependency order for planning only.
    // A cycle and its downstream consumers cannot be assigned a stage.
    public IEnumerable<ReleaseStage> GetWorkflow()
    {
        var remaining = Steps.Concat(Blocked).OrderBy(s => s.Warnings.Count != 0 || s.WaitingFor.Count != 0)
            .ThenBy(s => s.Repository.Name, StringComparer.Ordinal)
            .ThenBy(s => s.Repository.Path, StringComparer.Ordinal).ToList();
        var scheduled = new HashSet<Repository>();
        var number = 1;
        while (remaining.Count > 0)
        {
            var stage = remaining.Where(s => s.Prerequisites.Keys.All(scheduled.Contains)).ToArray();
            if (stage.Length == 0)
                break;
            yield return new ReleaseStage(number++, stage);
            scheduled.UnionWith(stage.Select(s => s.Repository));
            remaining.RemoveAll(s => scheduled.Contains(s.Repository));
        }

        var commits = FollowUpCommits.ToLookup(c => scheduled.Contains(c.Repository) &&
            c.Updates.All(u => scheduled.Contains(u.Provider)));
        if (commits.Contains(true))
            yield return new ReleaseStage(number, []) { Commits = commits[true].ToArray() };
        if (remaining.Count > 0)
            yield return new ReleaseStage(null, remaining) { Commits = commits[false].ToArray() };
    }
}
