using System.IO.Compression;
using Kavics.GittLib;
using Kavics.GittLib.Controllers;
using Kavics.GittLib.Models;
using Kavics.GittLib.ReleasePlanning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NuGet.Versioning;

namespace GittLib.Tests;

[TestClass]
public sealed class DiscoveryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("gitt-rsim-");

    [TestCleanup]
    public void CleanUp() => _root.Delete(recursive: true);

    private string Write(string path, string xml)
    {
        var file = Path.GetFullPath(path, _root.FullName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, xml);
        return file;
    }

    private Repository[] Discover(bool evaluateProjects = true, bool explicitNuspecOnly = false)
    {
        var controller = new LocalRepositoryController(new GitTools(null!), new NugetTools());
        return controller.DiscoverRepositories(_root.FullName, false, new Progress<string>(), evaluateProjects, explicitNuspecOnly);
    }

    private sealed class RecordingFeed : IPackageFeed
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Queries { get; } = new();

        public Task<IReadOnlyCollection<NuGetVersion>> GetVersionsAsync(string packageId, CancellationToken token)
        {
            Queries.Add(packageId);
            return Task.FromResult<IReadOnlyCollection<NuGetVersion>>(
                packageId == "IndexIntegrityChecker" ? [NuGetVersion.Parse("1.0.0")] : []);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DiscoverySkipsEntireTestResultsTrees(bool evaluateProjects)
    {
        const string cached = "<package><metadata><id>AngleSharp</id><version>1.2.0</version></metadata></package>";
        Write("Repo/TestResults/index-integrity-nuget-cache/anglesharp/1.2.0/anglesharp.nuspec", cached);
        Write("Repo/TestResults/index-integrity-path/index-integrity-path-packages/anglesharp/1.2.0/anglesharp.nuspec", cached);
        Write("Repo/tests/TESTRESULTS/run/Invalid.csproj", "invalid XML");
        Write("TestResults/cache/anglesharp.nuspec", cached);
        Write("Repo/TestResultsReader/Reader.nuspec",
            "<package><metadata><id>Reader</id><version>1.0.0</version></metadata></package>");

        var repo = Discover(evaluateProjects).Single();
        Assert.AreEqual("Reader", repo.Projects.Single().Components.Single().Id);
        var feed = new RecordingFeed();
        var plan = await new ReleasePlanner(feed).PlanAsync([repo]);
        Assert.IsTrue(plan.CanRelease);
        Assert.AreEqual("Reader", feed.Queries.Single());
    }

    [TestMethod]
    public void DiscoverySkipsRootsInsideTestResults()
    {
        var file = Write("Repo/TestResults/cache/Cached.csproj", "<Project/>");
        var controller = new LocalRepositoryController(new GitTools(null!), new NugetTools());
        var repos = controller.DiscoverRepositories(Path.GetDirectoryName(file)!, false, new Progress<string>());
        Assert.IsEmpty(repos);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OrdinaryProjectsNeverBecomePublishedPackages(bool evaluateProjects)
    {
        Write("Repo/Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GeneratePackageOnBuild>True</GeneratePackageOnBuild>
                <Version>1.3.0-dev</Version>
              </PropertyGroup>
            </Project>
            """);
        Write("Repo/Tests/IndexIntegrityChecker.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Library/Library.csproj"/>
                <ProjectReference Include="missing-debug-helper.csproj"/>
              </ItemGroup>
            </Project>
            """);
        foreach (var (name, settings) in new Dictionary<string, string>
        {
            ["VersionOnly"] = "",
            ["Disabled"] = "<GeneratePackageOnBuild>false</GeneratePackageOnBuild>",
            ["NotPublishable"] = "<GeneratePackageOnBuild>true</GeneratePackageOnBuild><IsPublishable>false</IsPublishable>",
            ["NotPackable"] = "<GeneratePackageOnBuild>true</GeneratePackageOnBuild><IsPackable>false</IsPackable>",
            ["DisabledSpec"] = "<IsPackable>false</IsPackable><NuspecFile>DisabledSpec.nuspec</NuspecFile>"
        })
            Write($"Repo/{name}/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>1.0.0</Version>{settings}</PropertyGroup>
                </Project>
                """);
        Write("Repo/DisabledSpec/DisabledSpec.nuspec",
            "<package><metadata><id>DisabledSpec</id><version>1.0.0</version></metadata></package>");

        var repo = Discover(evaluateProjects).Single();
        var feed = new RecordingFeed();
        var plan = await new ReleasePlanner(feed).PlanAsync([repo]);
        Assert.IsTrue(plan.CanRelease, string.Join("\n", plan.Blocked.SelectMany(s => s.Errors)));
        Assert.AreEqual("Library", feed.Queries.Single());
        var step = plan.Steps.Single();
        Assert.AreEqual("Library", step.Packages.Single().Id);
        Assert.IsFalse(step.BuildOrder.Any(line => line.Contains("IndexIntegrityChecker")));
        Assert.AreEqual("Library", repo.Projects.Single(p => p.Name == "IndexIntegrityChecker").Dependencies.Single().Name);
    }

    [TestMethod]
    public async Task EvaluatesSdkPropertiesCentralVersionsAndCrossRepositoryProjects()
    {
        const string core = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>Acme.Core</AssemblyName>
                <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
                <Version>3.2.1.1</Version>
                <PackageVersion Condition="'$(Configuration)' == 'Release'">4.5.6-rc.2</PackageVersion>
              </PropertyGroup>
            </Project>
            """;
        var file = Write("Z/Core/Common.csproj", core);
        var props = Write("A/Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="acme.core" Version="4.5.5"/></ItemGroup>
            </Project>
            """);
        Write("A/Bridge/Common.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net9.0;net10.0</TargetFrameworks>
                <Version>2.0.0</Version>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="acme.core" />
              </ItemGroup>
            </Project>
            """);
        Write("A/Client/Client.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>2.3.4</Version></PropertyGroup>
              <PropertyGroup><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Bridge/Common.csproj"/>
                <ProjectReference Include="../../Z/Core/Common.csproj"/>
              </ItemGroup>
            </Project>
            """);
        Write("A/obj/Generated.nuspec", "ignored");
        var repos = Discover();
        var client = repos[0].Projects.Single(p => p.Name == "Client");
        Assert.AreEqual(2, client.Dependencies.Count);
        Assert.AreEqual(1, repos[0].Projects.SelectMany(p => p.Components).Count());
        Assert.AreEqual("Acme.Core", repos[1].Projects.Single().Components.Single().Id);

        using var feed = new PackageFeed(Directory.CreateDirectory(Path.Combine(_root.FullName, "feed")).FullName);
        var plan = await new ReleasePlanner(feed).PlanAsync(repos);
        Assert.IsTrue(plan.CanRelease, string.Join("\n", plan.Blocked.SelectMany(s => s.Errors)));
        Assert.AreEqual("Z", plan.Steps.First().Repository.Name);
        var update = plan.Steps.Last().Updates.Single();
        Assert.AreEqual(props, update.File);
        Assert.AreEqual("4.5.5", update.From);
        Assert.AreEqual("4.5.6", update.To);
        Assert.AreEqual(core, File.ReadAllText(file));
    }

    [TestMethod]
    public async Task PackagedProjectReferenceRequiresReleaseButPrivateReferenceOnlyBuildsFromSource()
    {
        Write("Z/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>2.0.0-rc.1</Version></PropertyGroup>
              <PropertyGroup><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup>
            </Project>
            """);
        foreach (var name in new[] { "Public", "Private" })
        {
            var assets = name == "Private" ? "all" : "none";
            Write($"{name}/Client.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PackageId>{name}.Client</PackageId>
                    <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
                    <Version>1.0.0</Version>
                  </PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Z/Library.csproj" PrivateAssets="{assets}"/></ItemGroup>
                </Project>
                """);
        }
        var repos = Discover();
        using var feed = new PackageFeed(Directory.CreateDirectory(Path.Combine(_root.FullName, "feed")).FullName);
        var plan = await new ReleasePlanner(feed).PlanAsync(repos);
        Assert.IsTrue(plan.CanRelease, string.Join("\n", plan.Blocked.SelectMany(s => s.Errors)));
        CollectionAssert.AreEqual(new[] { "Private", "Z", "Public" }, plan.Steps.Select(s => s.Repository.Name).ToArray());
        Assert.IsEmpty(plan.Steps.First().Prerequisites);
        Assert.Contains("Library 2.0.0", plan.Steps.Last().Prerequisites.Single().Value.Single());
        Assert.AreEqual("Library", plan.Steps.Last().RequiredPackages.Single().Id);
        Assert.IsEmpty(plan.Steps.Last().Updates);
    }

    [TestMethod]
    public async Task ReleaseIgnoresLooseAndNoneIncludedNuspecsThatWouldCreateACycle()
    {
        Write("sensenet/Services/Services.csproj", """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup><None Include="Services.Install.nuspec"/></ItemGroup>
            </Project>
            """);
        Write("sensenet/Services/Services.Install.nuspec", """
            <package><metadata>
              <id>Services.Install</id><version>7.7.16</version>
              <dependencies><dependency id="Local" version="7.4.2"/></dependencies>
            </metadata></package>
            """);
        Write("sensenet/Core/Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><Version>7.9.0-dev</Version>
                <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
              </PropertyGroup>
            </Project>
            """);
        Write("sensenet/Core/Core.nuspec", "unused and invalid");
        Write("sensenet/archive/Unused.nuspec", "unused and invalid");
        Write("search/Local.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><Version>7.6.0-dev</Version>
                <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="Core" Version="7.8.0"/></ItemGroup>
            </Project>
            """);

        var repos = Discover(explicitNuspecOnly: true);
        var feed = new RecordingFeed();
        var plan = await new ReleasePlanner(feed).PlanAsync(repos);
        Assert.IsTrue(plan.CanRelease, string.Join("\n", plan.Blocked.SelectMany(s => s.Errors)));
        CollectionAssert.AreEquivalent(new[] { "Core", "Local" }, feed.Queries.ToArray());
        CollectionAssert.AreEqual(new[] { "sensenet", "search" }, plan.Steps.Select(s => s.Repository.Name).ToArray());
    }

    [TestMethod]
    [DataRow("GeneratePackageOnBuild")]
    [DataRow("PackAsTool")]
    public async Task ReleaseReadsOnlyTheProducerSelectedNuspec(string flag)
    {
        Write("R/Client/Client.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><Version>3.1.0-rc.2</Version>
                <{flag}>true</{flag}>
                <NuspecFile Condition="'$(Configuration)' == 'Release'">../specs/Selected.nuspec</NuspecFile>
              </PropertyGroup>
            </Project>
            """);
        var path = Write("R/specs/Selected.nuspec", """
            <package><metadata>
              <id>Selected.Client</id><version>$version$</version>
              <dependencies><dependency id="Core" version="1.0.0"/></dependencies>
            </metadata></package>
            """);
        Write("R/specs/Other.nuspec", "unused and invalid");
        Write("R/Core/Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><Version>1.2.0</Version>
                <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
              </PropertyGroup>
            </Project>
            """);

        var repo = Discover(explicitNuspecOnly: true).Single();
        var client = repo.Projects.Single(p => p.Name == "Client").Components.Single();
        Assert.AreEqual("Selected.Client", client.Id);
        Assert.AreEqual("3.1.0-rc.2", client.Version);
        var plan = await new ReleasePlanner(new RecordingFeed()).PlanAsync([repo]);
        Assert.IsTrue(plan.CanRelease);
        Assert.AreEqual(new ReferenceUpdate(path, "Core", "1.0.0", "1.2.0"), plan.Steps.Single().Updates.Single());
    }

    [TestMethod]
    public void ReleaseIgnoresNuspecFilesOfNonPublishingProjects()
    {
        foreach (var (name, settings) in new Dictionary<string, string>
        {
            ["NoOptIn"] = "",
            ["Disabled"] = "<GeneratePackageOnBuild>false</GeneratePackageOnBuild>",
            ["NotPackable"] = "<GeneratePackageOnBuild>true</GeneratePackageOnBuild><IsPackable>false</IsPackable>",
            ["NotPublishable"] = "<PackAsTool>true</PackAsTool><IsPublishable>false</IsPublishable>"
        })
            Write($"R/{name}.csproj", $"""
                <Project><PropertyGroup>{settings}<NuspecFile>{name}.nuspec</NuspecFile></PropertyGroup></Project>
                """);
        Write("R/NoOptIn.nuspec", "<package><metadata><id>Ignored</id><version>1.2.3</version></metadata></package>");
        var projects = Discover(explicitNuspecOnly: true).Single().Projects;
        Assert.IsEmpty(projects.SelectMany(p => p.Components));
        Assert.IsEmpty(projects.SelectMany(p => p.DiscoveryErrors));
    }

    [TestMethod]
    public async Task ReleaseReportsMissingNuspecOfPublishingProject()
    {
        Write("R/Client.csproj", """
            <Project><PropertyGroup>
              <GeneratePackageOnBuild>true</GeneratePackageOnBuild><NuspecFile>Missing.nuspec</NuspecFile>
            </PropertyGroup></Project>
            """);
        var plan = await new ReleasePlanner(new RecordingFeed()).PlanAsync(Discover(explicitNuspecOnly: true));
        Assert.Contains("Missing NuspecFile:", plan.Blocked.Single().Errors.Single());
    }

    [TestMethod]
    public async Task NuspecReferencesStayWithTheirPackageAndUnresolvedPathsAreReported()
    {
        Write("R/Old.csproj", """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup><ProjectReference Include="missing.csproj"/></ItemGroup>
            </Project>
            """);
        Write("R/packages.config", """<packages><package id="Tools" version="3.1.0"/></packages>""");
        foreach (var id in new[] { "One", "Two" })
            Write($"R/{id}.nuspec", $"""
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                  <metadata>
                    <id>Acme.{id}</id><version>1.0.0</version>
                    <dependencies><group targetFramework="net10.0">
                      <dependency id="Base.{id}" version="1.0.0" />
                    </group></dependencies>
                  </metadata>
                </package>
                """);
        var repo = Discover().Single();
        var project = repo.Projects.Single();
        Assert.Contains("missing.csproj", project.ReferenceErrors.Single());
        var plan = await new ReleasePlanner(new RecordingFeed()).PlanAsync([repo]);
        Assert.Contains("missing.csproj", plan.Blocked.Single().Errors.Single());
        Assert.AreEqual("Tools", project.Packages.Single().Id);
        Assert.AreEqual(2, project.Components.Count);
        foreach (var package in project.Components)
            Assert.AreEqual("Base." + package.Name, package.Dependencies.Single().Id);
    }

    [TestMethod]
    public async Task LocalSourceDistinguishesExistingStablePrereleaseAndMissingPackage()
    {
        foreach (var version in new[] { "1.0.0", "1.0.1-dev", "2.0.0" })
        {
            using var archive = ZipFile.Open(Path.Combine(_root.FullName, $"Example.{version}.nupkg"), ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("Example.nuspec").Open());
            writer.Write($"""
                <package><metadata><id>Example</id><version>{version}</version>
                <authors>Tests</authors><description>Example</description></metadata></package>
                """);
        }
        using var feed = new PackageFeed(_root.FullName);
        var versions = await feed.GetVersionsAsync("Example", CancellationToken.None);
        Assert.AreEqual(3, versions.Count);
        Assert.IsEmpty(await feed.GetVersionsAsync("Missing", CancellationToken.None));
        Assert.IsTrue(versions.Any(v => v.ToNormalizedString() == "1.0.0"));
        Assert.IsFalse(versions.Any(v => v.ToNormalizedString() == "1.0.1"));
    }
}
