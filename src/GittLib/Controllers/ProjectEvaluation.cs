using System.Diagnostics;
using System.Text.Json;
using Kavics.GittLib.Models;

namespace Kavics.GittLib.Controllers;

// Query the installed SDK without running a restore, build or pack target.
internal static class ProjectEvaluation
{
    public static void Read(Project project)
    {
        var evaluation = Evaluate(project, null);
        var properties = evaluation.GetProperty("Properties");
        project.Version = Value(properties, "PackageVersion");
        if (ReadPackageSettings(project, name => Value(properties, name)))
        {
            var id = Value(properties, "PackageId");
            if (string.IsNullOrWhiteSpace(id))
                project.DiscoveryErrors.Add("Missing PackageId.");
            else
                project.Components.Add(new Component(id, project.Version, PublishedVersion.Empty, project.PrjPath, project));
        }

        var frameworks = Value(properties, "TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (frameworks.Length == 0)
            ReadItems(project, evaluation, Value(properties, "TargetFramework"));
        else
            foreach (var framework in frameworks)
                ReadItems(project, Evaluate(project, framework), framework);
    }

    // The SDK supplies IsPackable=true, a PackageId and a version even for ordinary utilities.
    // A project with a separate nuspec is handled by ReadSpec instead.
    internal static bool ReadPackageSettings(Project project, Func<string, string?> property)
    {
        bool? Flag(string name) => bool.TryParse(property(name), out var value) ? value : null;
        project.CanPack = Flag("IsPackable") != false && Flag("IsPublishable") != false;
        project.ProducesPackage = project.CanPack &&
            (Flag("GeneratePackageOnBuild") == true || Flag("PackAsTool") == true);
        if (property("NuspecFile")?.Trim() is { Length: > 0 } nuspec)
            project.NuspecFile = Path.GetFullPath(nuspec.Replace('\\', Path.DirectorySeparatorChar), project.Path);

        return project.ProducesPackage && project.NuspecFile == null;
    }

    private static void ReadItems(Project project, JsonElement evaluation, string framework)
    {
        var items = evaluation.GetProperty("Items");
        var properties = evaluation.GetProperty("Properties");
        var includeDependencies = project.Components.Count > 0 &&
            !Value(properties, "SuppressDependenciesWhenPacking").Equals("true", StringComparison.OrdinalIgnoreCase) &&
            !Value(properties, "PackAsTool").Equals("true", StringComparison.OrdinalIgnoreCase);
        foreach (var reference in items.GetProperty("ProjectReference").EnumerateArray())
        {
            var path = Value(reference, "FullPath");
            if (!project.ProjectReferences.Contains(path))
                project.ProjectReferences.Add(path);
            if (includeDependencies &&
                !Value(reference, "PrivateAssets").Equals("all", StringComparison.OrdinalIgnoreCase) &&
                !Value(reference, "ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase) &&
                !Value(reference, "TreatAsPackageReference").Equals("false", StringComparison.OrdinalIgnoreCase))
                project.PackagedProjectReferences.Add(path);
        }

        var versions = items.GetProperty("PackageVersion").EnumerateArray()
            .ToDictionary(item => Value(item, "Identity"), StringComparer.OrdinalIgnoreCase);
        foreach (var reference in items.GetProperty("PackageReference").EnumerateArray())
        {
            if (Value(reference, "IsImplicitlyDefined").Equals("true", StringComparison.OrdinalIgnoreCase))
                continue;
            var id = Value(reference, "Identity");
            var source = reference;
            var version = Value(reference, "VersionOverride");
            if (version.Length == 0)
                version = Value(reference, "Version");
            if (version.Length == 0 && versions.TryGetValue(id, out var central))
            {
                version = Value(central, "Version");
                source = central;
            }
            project.Packages.Add(new Package(id, version, framework, project, Value(source, "DefiningProjectFullPath")));
        }
    }

    private static string Value(JsonElement element, string key) =>
        element.TryGetProperty(key, out var property) ? property.GetString() ?? "" : "";

    private static JsonElement Evaluate(Project project, string? framework)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                "msbuild", project.PrjPath, "-nologo", "-verbosity:quiet", "-property:Configuration=Release",
                "-getProperty:PackageVersion,PackageId,IsPackable,IsPublishable,GeneratePackageOnBuild," +
                    "NuspecFile,TargetFrameworks,TargetFramework,SuppressDependenciesWhenPacking,PackAsTool",
                "-getItem:PackageReference,ProjectReference,PackageVersion"
            },
            WorkingDirectory = project.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        if (framework != null)
            info.ArgumentList.Add("-property:TargetFramework=" + framework);
        info.Environment["DOTNET_NOLOGO"] = "1";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start dotnet msbuild.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidDataException("MSBuild evaluation timed out.");
        }
        var output = stdout.GetAwaiter().GetResult();
        var error = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidDataException($"MSBuild evaluation failed: {(error.Length == 0 ? output : error).Trim()}");
        return JsonSerializer.Deserialize<JsonElement>(output);
    }
}
