using Kavics.GittLib.ReleasePlanning;

namespace GitT.Commands;

internal static class ReleasePlanWriter
{
    public static void Write(ReleasePlan plan, TextWriter output)
    {
        output.WriteLine(plan.CanRelease ? "RELEASE WORKFLOW" : "INCOMPLETE RELEASE WORKFLOW");
        if (plan.Steps.Count == 0 && plan.CanRelease)
            output.WriteLine("No packages to release.");

        var stages = plan.GetWorkflow().ToArray();
        if (stages.Length > 0)
        {
            output.WriteLine("Release each repository as a unit. Independent releases can run in parallel.");
            foreach (var stage in stages)
            {
                var heading = stage.Number is int n ? $"Stage {n}" : "No order";
                var names = stage.Releases.Select(s => $"{s.Repository.Name} [{Status(s)}]")
                    .Concat(stage.Commits.Select(c => $"{c.Repository.Name} [{CommitStatus(c)}]"));
                output.WriteLine($"  {heading}  {string.Join(", ", names)}");
            }
        }

        if (!plan.CanRelease)
        {
            output.WriteLine("\nBLOCKERS");
            foreach (var step in stages.SelectMany(s => s.Releases).Where(s => s.Errors.Count > 0))
            {
                output.WriteLine($"  {step.Repository.Name}");
                foreach (var error in step.Errors.Order(StringComparer.Ordinal))
                    output.WriteLine($"    ERROR  {error.ReplaceLineEndings(Environment.NewLine + "           ")}");
            }
            output.WriteLine("  Resolve the reported issues and rerun Components -RSIM with the same source.");
            output.WriteLine("  Blocked releases and follow-up commits are previews only.");
            if (stages.Any(s => s.Number == null))
                output.WriteLine("  Resolve the dependency cycle before scheduling its members or their consumers.");
        }

        foreach (var stage in stages)
            foreach (var step in stage.Releases)
                WriteStep(step, stage.Number);

        if (plan.OtherConsumers.Count > 0)
        {
            output.WriteLine("\nREVIEW OTHER CONSUMERS (not scheduled)");
            foreach (var update in plan.OtherConsumers)
                output.WriteLine($"  {update.File}  {update.Id}  {update.From} -> {update.To}");
        }

        foreach (var stage in stages)
            foreach (var commit in stage.Commits)
                WriteCommit(commit, stage.Number);

        static string Status(RepositoryRelease step) =>
            step.Errors.Count > 0 ? "BLOCKED" : step.Prerequisites.Count > 0 ? "AFTER PREREQUISITES" : "READY";

        static string CommitStatus(FollowUpCommit commit) =>
            commit.IsBlocked ? "COMMIT ONLY, BLOCKED" : "COMMIT ONLY";

        void WriteCommit(FollowUpCommit commit, int? stage)
        {
            var heading = stage is int n ? $"STAGE {n}" : "UNSCHEDULED";
            output.WriteLine($"\n{heading}  {commit.Repository.Name}  [{CommitStatus(commit)}]");
            var providers = commit.Updates.Select(u => u.Provider.Name).Distinct();
            output.WriteLine($"  1. Verify completed releases and package versions in the target feed: {string.Join(", ", providers)}");
            output.WriteLine("  2. Update the following package references after publication");
            foreach (var group in commit.Updates.GroupBy(u => (u.Provider, u.Id, u.From, u.To)))
            {
                var (_, id, from, to) = group.Key;
                output.WriteLine($"     {id}  {from} -> {to ?? "(new target required)"}");
                foreach (var update in group)
                    output.WriteLine($"       {Path.GetRelativePath(commit.Repository.Path, update.File)}");
            }
            output.WriteLine("  3. Restore, build and test the affected projects");
            foreach (var project in commit.Projects.Except(commit.Updates.Select(u => u.File)))
                output.WriteLine($"     {Path.GetRelativePath(commit.Repository.Path, project)}");
            output.WriteLine($"  4. Review the diff and commit the reference updates in {commit.Repository.Name}. No package release.");
            if (commit.IsBlocked)
                output.WriteLine("  STOP  Resolve blockers and regenerate the plan before applying this commit.");
        }

        void WriteStep(RepositoryRelease step, int? stage)
        {
            var heading = stage is int n ? $"STAGE {n}" : "UNSCHEDULED";
            output.WriteLine($"\n{heading}  {step.Repository.Name}  [{Status(step)}]");
            var number = 0;
            void Action(string title) => output.WriteLine($"  {++number}. {title}");

            if (step.Prerequisites.Count > 0)
            {
                Action(stage == null ? "Review unresolved dependencies" : "Verify prerequisite releases in the target feed");
                foreach (var repository in step.Prerequisites.Keys)
                {
                    var versions = step.RequiredPackages.Where(p => p.Component.Project.Repository == repository)
                        .OrderBy(p => p.Id, StringComparer.Ordinal)
                        .Select(p => $"{p.Id} {p.Target?.ToNormalizedString() ?? "(invalid target)"}");
                    output.WriteLine($"     {repository.Name}  {string.Join(", ", versions)}");
                }
            }

            var targets = step.Packages.Where(p => p.Status == ReleaseStatus.Publish).ToArray();
            if (targets.Length > 0)
            {
                Action(step.Errors.Count == 0 ? "Prepare the final package versions" : "Review proposed package versions");
                foreach (var item in targets)
                {
                    var target = item.Target!.ToNormalizedString();
                    var change = item.Component.Version == target ? $"{target} (unchanged)" : $"{item.Component.Version} -> {target}";
                    output.WriteLine($"     {item.Id}  {change}  {item.Location}");
                }
            }

            if (step.Updates.Count > 0)
            {
                Action(step.Errors.Count == 0 ? "Update dependency versions" : "Review proposed dependency updates");
                foreach (var update in step.Updates.OrderBy(u => u.File, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal))
                    output.WriteLine($"     {Path.GetRelativePath(step.Repository.Path, update.File)}  {update.Id}  {update.From} -> {update.To}");
            }

            if (step.Errors.Count > 0 || stage == null)
            {
                output.WriteLine("  STOP  Resolve blockers and regenerate the plan before releasing this repository.");
                return;
            }

            Action("Build and pack in this order");
            foreach (var operation in step.BuildOrder)
                output.WriteLine($"     {operation}");
            Action("Run the repository tests and check the package versions and dependencies.");
            Action("Publish these packages together");
            foreach (var item in targets)
                output.WriteLine($"     {item.Id} {item.Target}");
            Action("Verify every published version in the target feed before starting dependent releases.");
        }
    }
}
