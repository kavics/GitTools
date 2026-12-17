using SenseNet.Tools.CommandLineArguments;

namespace GitT.Commands
{
    internal class ComponentsArguments
    {
        [CommandLineArgument(aliases: "N", helpText: "Fetches every component version from nuget.org.")]
        public bool Nuget { get; set; }

        [CommandLineArgument(aliases: "R,Ref,Refs", helpText: "Lists referred components.")]
        public bool References { get; set; }

        [CommandLineArgument(aliases: "G", helpText: "List all dependencies (reverse references).")]
        public bool Graph { get; set; }

        [CommandLineArgument(aliases: "SR,RS,RSim", helpText: "Plans whole-repository releases using exact final package versions.")]
        public bool SimulateRelease { get; set; }

        [CommandLineArgument(aliases: "Feed", helpText: "NuGet source for -RSim (HTTPS URL or package directory, default nuget.org).")]
        public string? Source { get; set; }

        [CommandLineArgument(aliases: "D,Diff", helpText: "Lists only the package that is different from the emitted package.")]
        public bool Differences { get; set; }

        [CommandLineArgument(aliases: "P", helpText: "Lists only the package whose identifier begins with this prefix.")]
        public string? Prefix { get; set; }

    }
}
