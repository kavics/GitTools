using System.Collections.Generic;
using System.Diagnostics;
using Kavics.GittLib.Models;

namespace Kavics.GittLib.Models
{
    [DebuggerDisplay("{" + nameof(Name) + "}")]
    public class Project
    {
        public Repository Repository { get; }
        public string PrjPath { get; }
        public string Path { get; }
        public string Name { get; }
        public string Version { get; set; } = "0.0";
        public List<Component> Components { get; } = new List<Component>();
        public List<Package> Packages { get; } = new List<Package>();
        public List<string> ProjectReferences { get; } = new List<string>();
        public HashSet<string> PackagedProjectReferences { get; } =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        public List<Project> Dependencies { get; } = new List<Project>();
        public List<string> DiscoveryErrors { get; } = new();
        public List<string> ReferenceErrors { get; } = new();
        public string? NuspecFile { get; set; }
        internal bool CanPack { get; set; } = true;
        internal bool ProducesPackage { get; set; }

        public Project(Repository repository, string prjPath)
        {
            Repository = repository;
            PrjPath = prjPath;
            Path = System.IO.Path.GetDirectoryName(prjPath) ?? string.Empty;
            Name = System.IO.Path.GetFileNameWithoutExtension(prjPath);
        }
    }
}
