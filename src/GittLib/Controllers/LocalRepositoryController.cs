using System.Xml.Linq;
using Kavics.GittLib.Models;
using System.Xml;

namespace Kavics.GittLib.Controllers;

public interface ILocalRepositoryController
{
    IEnumerable<RepositoryInfo> GetRepositoriesForStatusCommand(string path, bool fetch);
    Repository[] DiscoverRepositories(string githubContainerPath, bool nuget, IProgress<string> progress,
        bool evaluateProjects = false, bool explicitNuspecOnly = false);
}

public class LocalRepositoryController : ILocalRepositoryController
{
    private readonly IGitTools _gitTools;
    private readonly INugetTools _nugetTools;
    public LocalRepositoryController(IGitTools gitTools, INugetTools nugetTools)
    {
        _gitTools = gitTools;
        _nugetTools = nugetTools;
    }

    public IEnumerable<RepositoryInfo> GetRepositoriesForStatusCommand(string path, bool fetch)
    {
        const string gitArgs = @"status -b -s";

        var repositories = Directory.GetDirectories(path)
            .Select(r =>
            {
                var name = Path.GetFileName(r);
                if (fetch)
                {
                    Console.Write("{0,-40}{1}", name, "fetching...\r");
                    _gitTools.Git(r, "fetch", out _, out _);
                }
                var gitOut = _gitTools.Git(r, gitArgs, out _, out _);
                var repo = new RepositoryInfo { Path = r, Name = name, IsGithub = true };
                ParseStatus(repo, gitOut);
                repo.Modified = new DateTime(Math.Max(repo.Modified.Ticks, GetLastFetchDate(r).Ticks));
                return repo;
            });
        return repositories;
    }
    private static void ParseStatus(RepositoryInfo repo, string gitOut)
    {
        var lines = gitOut.Split(Environment.NewLine.ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            repo.IsGithub = false;
            return;
        }
        // parse branch (example: "## master...origin/master")
        var branchSrc = lines[0].Substring(3).Split(new[] { "...", " " }, StringSplitOptions.RemoveEmptyEntries);
        var branch = branchSrc[0];
        var commitStatus = CommitStatus.Default;
        var commitStatusText = string.Empty;
        if (branchSrc.Length == 1)
        {
            commitStatus = CommitStatus.Local;
            commitStatusText = "LOCAL";
        }
        else if (branchSrc.Length > 2)
        {
            commitStatus = branchSrc[2] == "[ahead" ? CommitStatus.Ahead : CommitStatus.Behind;
            commitStatusText = string.Join(" ", branchSrc.Skip(2).ToArray());
        }

        // parse lines of file statuses (example: " M src/Tests/....cs")
        var additions = 0;
        var modifications = 0;
        var deletions = 0;
        var others = 0;
        var modified = DateTime.MinValue;
        if (lines.Length > 1)
        {
            foreach (var line in lines.Skip(1))
            {
                string path;
                if (line.StartsWith("R  "))
                {
                    var p = line.IndexOf(" -> ", StringComparison.Ordinal);
                    if (p < 0)
                        throw new InvalidOperationException("Line is not parsed: " + line);
                    path = Path.Combine(repo.Path, line.Substring(p + 4));
                }
                else
                {
                    path = Path.Combine(repo.Path, line.Substring(3));
                }
                var time = DateTime.MinValue;
                if (Directory.Exists(path))
                    time = Directory.GetLastWriteTime(path);
                if (File.Exists(path))
                    time = File.GetLastWriteTime(path);
                if (time > modified)
                    modified = time;

                switch (line.TrimStart()[0])
                {
                    case 'A': additions++; break;
                    case 'M': modifications++; break;
                    case 'D': deletions++; break;
                    default: others++; break;
                }
            }
        }
        var status = additions + modifications + deletions + others == 0
            ? "" // "≡" 
            : $"+{additions} ~{modifications} -{deletions}";
        if (others != 0)
            status += $" ?{others}";
        status += (status.Length == 0 ? "" : " ") + commitStatusText;

        repo.Branch = branch;
        repo.CommitStatus = commitStatus;
        repo.Status = status;
        repo.Modified = modified;
    }
    private static DateTime GetLastFetchDate(string path)
    {
        var filePath = Path.Combine(path, @".git\HEAD");
        var result = File.GetLastWriteTime(filePath);

        filePath = Path.Combine(path, @".git\FETCH_HEAD");
        if (File.Exists(filePath))
            result = Max(result, File.GetLastWriteTime(filePath));

        filePath = Path.Combine(path, @".git\COMMIT_EDITMSG");
        if (File.Exists(filePath))
            result = Max(result, File.GetLastWriteTime(filePath));

        return result;
    }
    private static DateTime Max(DateTime value1, DateTime value2)
    {
        return value2 > value1 ? value2 : value1;
    }

    public Repository[] DiscoverRepositories(string githubContainerPath, bool nuget, IProgress<string> progress,
        bool evaluateProjects = false, bool explicitNuspecOnly = false)
    {
        var root = Path.GetFullPath(githubContainerPath);
        if (IsUnderTestResults(root))
            return [];

        var git = Path.Combine(root, ".git");
        var paths = Directory.Exists(git) || File.Exists(git) || Directory.EnumerateFiles(root, "*.csproj").Any()
            ? new[] { root }
            : Subdirectories(root).Order(StringComparer.Ordinal).ToArray();
        var repos = paths.Select(path => new Repository(path)).ToArray();
        var specs = explicitNuspecOnly ? null : new Dictionary<Repository, List<string>>();
        foreach (var repo in repos)
        {
            progress.Report(repo.Name);
            specs?.Add(repo, new());
            DiscoverFiles(repo, repo.Path, specs?[repo]);
        }

        var projects = repos.SelectMany(r => r.Projects).ToArray();
        var options = new ParallelOptions { MaxDegreeOfParallelism = evaluateProjects ? 4 : 1 };
        Parallel.ForEach(projects, options, project =>
        {
            try
            {
                var xml = XDocument.Load(project.PrjPath);
                if (evaluateProjects && (xml.Root?.Attribute("Sdk") != null ||
                    xml.Root?.Elements().Any(e => e.Name.LocalName == "Sdk") == true))
                    ProjectEvaluation.Read(project);
                else
                    ParseProjectXml(project, xml, nuget);
                var config = Path.Combine(project.Path, "packages.config");
                if (File.Exists(config))
                {
                    foreach (var item in XDocument.Load(config).Descendants("package"))
                        if (item.Attribute("id") is { } id)
                            project.Packages.Add(new Package(id.Value, (string?)item.Attribute("version"),
                                (string?)item.Attribute("targetFramework"), project, config));
                }
            }
            catch (Exception ex) when (ex is IOException or XmlException or InvalidDataException or
                System.Text.Json.JsonException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                project.DiscoveryErrors.Add(ex.Message);
            }
        });

        var byPath = projects.ToDictionary(p => p.PrjPath, PathComparer);
        foreach (var project in projects)
        {
            foreach (var reference in project.ProjectReferences)
            {
                var target = Path.GetFullPath(reference.Replace('\\', Path.DirectorySeparatorChar), project.Path);
                if (byPath.TryGetValue(target, out var dependency))
                    project.Dependencies.Add(dependency);
                else
                    project.ReferenceErrors.Add($"Unresolved ProjectReference: {reference}");
            }
            if (project.NuspecFile is not { } path || IsUnderTestResults(path) ||
                !(explicitNuspecOnly ? project.ProducesPackage : project.CanPack))
                continue;
            if (!File.Exists(path))
                project.DiscoveryErrors.Add($"Missing NuspecFile: {path}");
            else if (explicitNuspecOnly)
                ReadSpec(project, path, nuget);
        }

        if (specs != null)
            foreach (var (repo, pathsInRepo) in specs)
                foreach (var path in pathsInRepo.Order(StringComparer.Ordinal))
                    ReadDiscoveredSpec(repo, path, nuget);
        return repos;
    }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private const string TestResultsDirectory = "testresults";

    private static bool IsUnderTestResults(string path) =>
        path.Split(Path.DirectorySeparatorChar).Contains(TestResultsDirectory, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Subdirectories(string directory) =>
        Directory.EnumerateDirectories(directory).Where(path =>
            Path.GetFileName(path).ToLowerInvariant() is not (".git" or ".github" or ".vs" or "obj" or "bin"
                or "packages" or "node_modules" or TestResultsDirectory) &&
            !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    private static void DiscoverFiles(Repository repo, string directory, List<string>? specs)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.csproj").Order(StringComparer.Ordinal))
            repo.Projects.Add(new Project(repo, file));
        specs?.AddRange(Directory.EnumerateFiles(directory, "*.nuspec"));
        foreach (var child in Subdirectories(directory).Order(StringComparer.Ordinal))
            DiscoverFiles(repo, child, specs);
    }

    private void ParseProjectXml(Project project, XDocument xml, bool nuget)
    {
        string? Value(string name) =>
            xml.Descendants().FirstOrDefault(e => e.Parent?.Name.LocalName == "PropertyGroup" && e.Name.LocalName == name)?.Value;

        var emitsPackage = ProjectEvaluation.ReadPackageSettings(project, Value);
        var version = Value("PackageVersion") ?? Value("Version");
        if (version != null)
        {
            project.Version = version;
            if (xml.Root?.Attribute("Sdk") != null && emitsPackage)
            {
                var id = Value("PackageId") ?? Value("AssemblyName") ?? project.Name;
                project.Components.Add(new Component(id, version, nuget ? GetNugetOrgVersion(id) : PublishedVersion.Empty,
                    project.PrjPath, project));
            }
        }
        foreach (var item in xml.Descendants())
        {
            if (item.Attribute("Include") is not { } include)
                continue;
            if (item.Name.LocalName == "ProjectReference")
                project.ProjectReferences.Add(include.Value);
            if (item.Name.LocalName == "PackageReference")
                project.Packages.Add(new Package(include.Value, (string?)item.Attribute("Version") ??
                    item.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value, null, project));
        }
    }

    private void ReadDiscoveredSpec(Repository repo, string path, bool nuget)
    {
        var owners = repo.Projects.Where(p => PathComparer.Equals(p.NuspecFile, path)).ToArray();
        if (owners.Length == 0)
            owners = repo.Projects.Where(p => p.PrjPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                && PathComparer.Equals(p.Path, Path.GetDirectoryName(path))).ToArray();
        if (owners.Length > 0 && owners.All(p => !p.CanPack))
            return;
        owners = owners.Where(p => p.CanPack).ToArray();
        if (owners.Length > 1)
        {
            foreach (var owner in owners)
                owner.DiscoveryErrors.Add($"Ambiguous owner of {path}. Specify NuspecFile explicitly.");
            return;
        }
        var project = owners.SingleOrDefault();
        if (project == null)
        {
            project = new Project(repo, path);
            repo.Projects.Add(project);
        }
        ReadSpec(project, path, nuget);
    }

    private void ReadSpec(Project project, string path, bool nuget)
    {
        try
        {
            var metadata = XDocument.Load(path).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
            var id = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "id")?.Value.Trim();
            var version = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "version")?.Value.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version))
                throw new InvalidDataException($"Missing id or version in {path}.");
            if (version == "$version$" && project.NuspecFile != null)
                version = project.Version;
            var component = new Component(id, version, nuget ? GetNugetOrgVersion(id) : PublishedVersion.Empty,
                path, project);
            project.Components.Add(component);
            foreach (var dep in metadata!.Descendants().Where(e => e.Name.LocalName == "dependency"))
                if (dep.Attribute("id") is { } depId)
                    component.Dependencies.Add(new Package(depId.Value, (string?)dep.Attribute("version"),
                        (string?)dep.Parent?.Attribute("targetFramework"), project, path));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException)
        {
            project.DiscoveryErrors.Add(ex.Message);
        }
    }

    public PublishedVersion GetNugetOrgVersion(string packageId)
    {
        return _nugetTools.GetLatestVersionAsync(packageId, CancellationToken.None).GetAwaiter().GetResult();
    }
}
