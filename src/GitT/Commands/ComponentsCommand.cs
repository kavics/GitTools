using Kavics.GittLib;
using Kavics.GittLib.Controllers;
using Kavics.GittLib.Models;
using Kavics.GittLib.ReleasePlanning;
using SenseNet.Tools.CommandLineArguments;

namespace GitT.Commands
{
    public class ComponentsCommand : ICommand
    {
        public string ShortInfo => "Discovers emitted/referenced Nuget packages. " +
                                   "Optionally checks the published versions in the nuget.org, " +
                                   "and other configured locations";

        public TextReader In { get; set; } = Console.In;
        public TextWriter Out { get; set; } = Console.Out;
        public CommandContext Context { get; set; } = null!;

        private ComponentsArguments _args = null!;
        private readonly ILocalRepositoryController _localRepositoryController;

        public ComponentsCommand(ILocalRepositoryController controller)
        {
            _localRepositoryController = controller;
        }

        public void Execute()
        {
            try
            {
                if (!Context.ParseArguments(out _args))
                    return;
            }
            catch (ParsingException e)
            {
                Console.Error.WriteLine(e.FormattedMessage);
                Environment.ExitCode = 2;
                return;
            }

            if (_args.SimulateRelease)
            {
                if (_args.Differences || _args.Graph || _args.References || _args.Prefix != null)
                {
                    Console.Error.WriteLine("-RSim plans complete repositories and cannot be combined with -D, -G, -R or -P.");
                    Environment.ExitCode = 2;
                    return;
                }

                using var feed = new PackageFeed(_args.Source ?? PackageFeed.DefaultSource);
                var repositories = _localRepositoryController.DiscoverRepositories(
                    Context.GithubContainer, false, new Progress<string>(), evaluateProjects: true, explicitNuspecOnly: true);
                var plan = new ReleasePlanner(feed).PlanAsync(repositories).GetAwaiter().GetResult();
                ReleasePlanWriter.Write(plan, Out);
                if (!plan.CanRelease)
                    Environment.ExitCode = 1;
                return;
            }

            if (_args.Source != null)
            {
                Console.Error.WriteLine("-Source requires -RSim.");
                Environment.ExitCode = 2;
                return;
            }
            if (_args.Differences || _args.Graph || _args.References)
                _args.Nuget = false;
            Run();
        }

        private void Run()
        {
            if (_args.References)
            {
                Console.WriteLine("REFERENCES");
            }
            else if (_args.Graph)
            {
                Console.WriteLine("DEPENDENCY GRAPH");
            }
            else
            {
                Console.WriteLine("COMPONENTS");
                if (_args.Nuget)
                {
                    Console.WriteLine("{0,-24} {1,-50} {2,-13} {3,-13} {4}", "Repository", "Component.Id", "Version", "nuget.org", "Published");
                    Console.WriteLine("======================== ================================================== ============= ============= ===========");
                }
                else
                {
                    Console.WriteLine("{0,-24} {1,-50} {2,-13}", "Repository", "Component.Id", "Version");
                    Console.WriteLine("======================== ================================================== ===============");
                }
            }

            var progress = new Progress<string>(name => { Console.Write($"Discover {name}                            \r"); });
            var repositories = _localRepositoryController
                .DiscoverRepositories(Context.GithubContainer, _args.Nuget, progress, evaluateProjects: _args.Graph);
            foreach (var project in repositories.SelectMany(r => r.Projects))
                foreach (var error in project.DiscoveryErrors.Concat(project.ReferenceErrors))
                    Console.Error.WriteLine($"{project.PrjPath}: {error}");
            Console.Write("                                                     \r");

            if (_args.Differences) // "components -diff"
            {
                var components = repositories.SelectMany(r => r.Projects).SelectMany(p => p.Components).ToArray();
                var packages =
                    repositories.SelectMany(r => r.Projects).SelectMany(p => p.Packages).ToArray();

                Console.WriteLine("DIFFERENT PACKAGES");
                Console.WriteLine();

                var incompatiblePackages = new List<(Package package, string version)>();
                if (!string.IsNullOrEmpty(_args.Prefix))
                    packages = packages
                        .Where(p => p.Id.StartsWith(_args.Prefix, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                foreach (var package in packages)
                {
                    var component = components.FirstOrDefault(c => c.Id.Equals(package.Id, StringComparison.OrdinalIgnoreCase));
                    if (component == null)
                        continue;
                    if (component.Version != package.Version)
                        incompatiblePackages.Add((package, component.Version));
                }

                Console.WriteLine("Project");
                Console.WriteLine("{0,-64} {1,-16} {2}", "    Component.Id", "Behind", "Latest");
                Console.WriteLine("===============================================================  ===============  ===============");
                foreach (var item in incompatiblePackages
                             .GroupBy(p => p.package.Project.Name, p => p, (x, y) => new { proj = x, refs = y.ToArray() }))
                {
                    Console.WriteLine(item.proj);
                    foreach (var @ref in item.refs)
                        Console.WriteLine("    {0,-60} {1,-16} {2}", @ref.package.Id, @ref.package.Version, @ref.version);
                }
            }
            else if (_args.References) // components -refs
            {
                foreach (var repo in repositories)
                {
                    foreach (var project in repo.Projects)
                        PrintProjectReferences(project, repositories);
                }
            }
            else if (_args.Graph) // components -graph
            {
                PrintDependencyGraph(repositories);
            }
            else // components | components -nuget
            {
                foreach (var repo in repositories)
                    foreach (var project in repo.Projects)
                        foreach (var component in project.Components)
                            PrintComponent(component);
            }
        }

        private void PrintDependencyGraph(Repository[] repositories)
        {
            var projects = repositories.SelectMany(r => r.Projects).ToArray();
            var components = projects.SelectMany(p => p.Components)
                .ToLookup(c => c.Id, StringComparer.OrdinalIgnoreCase);
            var repoEdges = new HashSet<(string From, string To)>();

            Console.WriteLine("What additional components should be updated if the current component is updated.");
            var packages = projects.SelectMany(GetFilteredReferences)
                .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var group in packages)
            {
                var sources = components[group.Key].ToArray();
                var component = sources.Length == 1 ? sources[0] : null;
                Console.WriteLine($"{group.Key} - {component?.Version} - {component?.Project.Repository.Name}");
                PrintConsumers(component?.Project, group.Select(p => p.Project).Distinct());
            }

            var projectRefs = projects.SelectMany(p => p.Dependencies.Select(dep => (Source: dep, Consumer: p)));
            foreach (var group in projectRefs.GroupBy(pair => pair.Source))
            {
                var source = group.Key;
                Console.WriteLine($"{source.Name} - {source.Version} - {source.Repository.Name} (project)");
                PrintConsumers(source, group.Select(pair => pair.Consumer).Distinct());
            }

            Console.WriteLine("\nREPOSITORY DEPENDENCY GRAPH");
            foreach (var group in repoEdges.OrderBy(e => e.From).ThenBy(e => e.To).GroupBy(e => e.From))
            {
                Console.WriteLine(group.Key);
                foreach (var edge in group)
                    Console.WriteLine($"    {edge.To}");
            }

            void PrintConsumers(Project? source, IEnumerable<Project> consumers)
            {
                foreach (var p in consumers)
                {
                    Console.WriteLine("    {0,-60} {1,-15} {2}", p.Name, p.Version, p.Repository.Name);
                    if (source != null && source.Repository != p.Repository)
                        repoEdges.Add((source.Repository.Name, p.Repository.Name));
                }
            }
        }

        private void PrintProjectReferences(Project project, Repository[] allRepositories)
        {
            var refs = GetFilteredReferences(project);
            if (!refs.Any() && !project.Dependencies.Any())
                return;

            Console.WriteLine("{0} - {1} - {2}", project.Name, project.Version, project.Repository.Name);
            foreach (var dependency in project.Dependencies)
                Console.WriteLine("    {0,-60} {1,-15}", dependency.Name, dependency.Version);
            foreach (var package in refs)
                Console.WriteLine("    {0,-60} {1,-15} {2}", package.Id, package.Version, GetRepositoryName(package, project.Repository.Name, allRepositories));
        }

        private string GetRepositoryName(Package package, string currentRepositoryName, Repository[] allRepositories)
        {
            var packageId = package.Id;
            var repo = allRepositories.FirstOrDefault(repo =>
                repo.Projects.Any(project =>
                    project.Components.Any(cmp => cmp.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase))));
            var name = repo?.Name ?? string.Empty;
            return currentRepositoryName == name ? string.Empty : name;
        }

        private List<Package> GetFilteredReferences(Project project)
        {
            var packages = project.Packages.Concat(project.Components.SelectMany(c => c.Dependencies)).ToList();
            var prefix = _args.Prefix;

            if (!string.IsNullOrEmpty(prefix))
                packages = packages
                    .Where(x => x.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            return packages;
        }

        private static void PrintComponent(Component component)
        {
            var published = component.NugetVersion.PublishedDate;
            var publishedString = published == DateTimeOffset.MinValue
                ? string.Empty
                : published.ToString("yyyy-MM-dd");
            Console.WriteLine("{0,-24} {1,-50} {2,-13} {3,-13} {4}",component.Project.Repository.Name , component.Id, component.Version, component.NugetVersion.Version, publishedString);
        }
    }
}
