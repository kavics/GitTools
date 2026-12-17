using System.Diagnostics;

namespace Kavics.GittLib.Models
{
    [DebuggerDisplay("{" + nameof(Id) + "}")]
    public class Package
    {
        public string Id { get; }
        public string Version { get; }
        public string TargetFramework { get; }
        public Project Project { get; set; }
        public string SourcePath { get; }

        public Package(string id, string? version, string? targetFramework, Project project, string? sourcePath = null)
        {
            Id = id;
            Version = version ?? string.Empty;
            TargetFramework = targetFramework ?? string.Empty;
            Project = project;
            SourcePath = sourcePath ?? project.PrjPath;
        }
    }
}
