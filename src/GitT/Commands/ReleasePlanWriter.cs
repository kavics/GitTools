using Kavics.GittLib.ReleasePlanning;

namespace GitT.Commands;

internal static class ReleasePlanWriter
{
    public static void Write(ReleasePlan plan, TextWriter output)
    {
        output.WriteLine("RELEASE WORKFLOW");
        var stages = plan.GetWorkflow().ToArray();
        if (stages.Length == 0)
            output.WriteLine("No packages to release.");
        else
        {
            output.WriteLine("Release each repository as a unit. Independent releases can run in parallel.");
            output.WriteLine("Package counts show how many to release out of the repository total.");
            var totals = stages.SelectMany(s => s.Releases).ToDictionary(s => s.Repository, s => s.Packages.Count);
            foreach (var stage in stages)
            {
                var heading = stage.Number is int n ? $"Stage {n}" : "No order";
                var names = stage.Releases.Select(s => $"{s.Repository.Name} {PackageCount(s)}" +
                        WaitFor(s.Prerequisites.Keys.Select(r => r.Name)))
                    .Concat(stage.Commits.Select(c => $"{c.Repository.Name} (0/{totals[c.Repository]})" +
                        WaitFor(c.Updates.Select(u => u.Provider.Name))));
                output.WriteLine($"  {heading}  {string.Join(", ", names)}");
            }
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

        static bool NeedsTarget(RepositoryRelease step, ReleasePackage item) =>
            item.Status == ReleaseStatus.Conflict || step.NeedsNewTarget.Contains(item);

        static string PackageCount(RepositoryRelease step)
        {
            var planned = step.Packages.Count(p => p.Status == ReleaseStatus.Publish || NeedsTarget(step, p));
            var newTargets = step.Packages.Count(p => NeedsTarget(step, p));
            var unresolved = step.Packages.Count(p => p.Status is ReleaseStatus.Unknown or ReleaseStatus.Invalid);
            var count = $"{planned}/{step.Packages.Count}";
            if (newTargets > 0)
                count += newTargets == 1 ? ", 1 needs a new target" : $", {newTargets} need new targets";
            if (unresolved > 0)
                count += $", {unresolved} unresolved";
            return $"({count})";
        }

        static string WaitFor(IEnumerable<string> names)
        {
            var dependencies = string.Join(", ", names.Distinct().Order(StringComparer.Ordinal));
            return dependencies.Length == 0 ? "" : $" [BLOCKED by {dependencies}]";
        }

        void WriteCommit(FollowUpCommit commit, int? stage)
        {
            var heading = stage is int n ? $"STAGE {n}" : "UNSCHEDULED";
            output.WriteLine($"\n{heading}  {commit.Repository.Name}");
            if (stage == null)
            {
                output.WriteLine("  1. Resolve the dependency cycle and rerun Components -RSIM before scheduling this commit.");
                return;
            }
            var providers = commit.Updates.Select(u => u.Provider.Name).Distinct();
            output.WriteLine($"  1. Verify the completed releases of {string.Join(", ", providers)} in the target feed.");
            output.WriteLine("  2. Update the following package references after publication");
            foreach (var group in commit.Updates.GroupBy(u => (u.Provider, u.Id, u.From, u.To)))
            {
                var (_, id, from, to) = group.Key;
                output.WriteLine($"     {id}  {from} -> {to ?? "(confirm the new target before updating)"}");
                foreach (var update in group)
                    output.WriteLine($"       {Path.GetRelativePath(commit.Repository.Path, update.File)}");
            }
            output.WriteLine("  3. Restore, build and test the affected projects");
            foreach (var project in commit.Projects.Except(commit.Updates.Select(u => u.File)))
                output.WriteLine($"     {Path.GetRelativePath(commit.Repository.Path, project)}");
            output.WriteLine($"  4. Review the diff and commit the reference updates in {commit.Repository.Name}. No package release.");
        }

        void WriteStep(RepositoryRelease step, int? stage)
        {
            var heading = stage is int n ? $"STAGE {n}" : "UNSCHEDULED";
            output.WriteLine($"\n{heading}  {step.Repository.Name}");
            var number = 0;
            void Action(string title) => output.WriteLine($"  {++number}. {title}");

            foreach (var warning in step.Warnings.Order(StringComparer.Ordinal))
                output.WriteLine($"  WARNING  {warning.ReplaceLineEndings(Environment.NewLine + "           ")}");

            if (stage == null)
            {
                Action("Resolve the dependency cycle and rerun Components -RSIM to determine the release order.");
                return;
            }

            if (step.Prerequisites.Count > 0)
            {
                Action("Verify prerequisite releases in the target feed");
                foreach (var repository in step.Prerequisites.Keys)
                {
                    var versions = step.RequiredPackages.Where(p => p.Component.Project.Repository == repository)
                        .OrderBy(p => p.Id, StringComparer.Ordinal)
                        .Select(p => $"{p.Id} {p.Target?.ToNormalizedString() ?? "(invalid target)"}");
                    output.WriteLine($"     {repository.Name}  {string.Join(", ", versions)}");
                }
            }

            foreach (var item in step.Packages)
            {
                if (item.Target == null)
                    Action($"Set a valid X.Y.Z version for {item.Id} in {item.Location}.");
                else if (NeedsTarget(step, item))
                    Action($"Choose an unpublished target version for {item.Id} in {item.Location}.");
                else if (item.Status == ReleaseStatus.Unknown)
                    Action($"Check the feed and verify whether {item.Id} {item.Target} is available.");
            }

            var targets = step.Packages.Where(p => p.Status == ReleaseStatus.Publish).ToArray();
            if (targets.Length > 0)
            {
                Action("Prepare the final package versions");
                foreach (var item in targets)
                {
                    var target = item.Target!.ToNormalizedString();
                    var change = item.Component.Version == target ? $"{target} (unchanged)" : $"{item.Component.Version} -> {target}";
                    output.WriteLine($"     {item.Id}  {change}  {item.Location}");
                }
            }

            if (step.Updates.Count > 0)
            {
                Action("Update dependency versions");
                foreach (var update in step.Updates.OrderBy(u => u.File, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal))
                    output.WriteLine($"     {Path.GetRelativePath(step.Repository.Path, update.File)}  {update.Id}  {update.From} -> {update.To}");
            }

            if (step.Warnings.Count > 0)
            {
                Action("After addressing the warnings, rerun Components -RSIM with the same source.");
                Action("Build, test, publish and verify only the targets confirmed by the updated plan.");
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
