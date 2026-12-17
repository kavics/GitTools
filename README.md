# GitTools
GitTools is an experimental tool for discovering and manipulating multiple GitHub repositories simultaneously. It can be useful if the code owner has more than one repositories that need to be modified in parallel.

GitTools requires the .NET 10 runtime and `git.exe`. To build the solution from source, install the .NET 10 SDK.

# INSTALLATION

There is no installation kit yet, but it is relatively easy to obtain and configure the tool. Follow these instructions:

STEP 1: **Download** the latest binaries from [github](https://github.com/kavics/GitTools/releases "GitTools releases").

STEP 2: **Extract** to a local directory and memorize the full path of the folder. <br/>
For example: `C:\Tools\GitTools`.

STEP 3: **Set the environment** of the command shell: run a *Powershell* instance and extend the `Path` environment variable with the directory where you extracted the tool. <br/>
For example: `$env:Path += ";C:\Tools\GitTools"`
> Warning: it is important that you run this command only once.

STEP 4: Change the **current directory** to the **container** of your local github repositories. <br/>
For example: `CD C:\Projects\github\MyRepos`

STEP 5: **Run GitTools** the first time. The tool uses the preinstalled git.exe from a configurable location. Default locations: <br/>
```
C:\Program Files\Git\bin\git.exe
C:\Program Files (x86)\Git\bin\git.exe
```
If one of these exists, the tool can run, otherwise it displays this message:
```
GitT cannot run because git.exe was not found.
Please configure the full path of git.exe with the following command:
GitT Configure GitExe <fullpath>
```
In this case git.exe need to be configured using the `Configure` command (see below).

# USAGE

GetTools executes subcommands. Command name is always the second word int the command line:<br/>
For example: ```> GitT Status```<br/>

These commands have their own arguments described below. 

## Help

These arguments mean the help request:
```
/? | -? | /h | -h | /help | -help | --help
```

Help argument can be used globally or after a command. Global help writes these lines:
```
Git Tools <version>
===================

Usage:
GitT </? | -? | /h | -h | /help | -help | --help>
GitT <command> [command-arguments]
GitT <command> </? | -? | /h | -h | /help | -help | --help>

Available commands:
  Components
  Configure
  Status
  ... <more commands are coming in the future>
```

# COMMANDS

## Configure

Customizes the GitTools environment. The settings are related to the current user and stored on the local machine.

### Usage:
```
GitT Configure [-G|-Git|-GitExe] [-I|-Internal|-InternalNuget] [-P|-Private|-PrivateNuget] [-?|...]
```

Without arguments the command queries the current setting. For example:
```
PS C:\Projects\github\MyRepos> GitT Configure
GitExe              D:\Program Files\Git\cmd
```
### Arguments:
- **GitExe**: Customizes the full path of 'git.exe' on the local filesystem.
- **Help**: Displays this command's help text. All alternatives: ?, -?, /?, -h, -H, /h, /H, -help, --help


## Status

Enumerates the currend directory's first level subdirectories as github repository clones and writes their own status information. Every repository is a line with four colums:
- **Repository**: The name of the repository. Normally the directory name and github repository name are equal.
- **Current branch**: The name of the checked out branch. The 'develop' branch is indicated by the default color, the 'master' is light blue, any other branch is written in yellow.
- **Status**: Status of the current branch. If it is empty, there are no changes. The available characters in this column:
  - '+': number of file additions.
  - '~': numer of modified files.
  - '-': numer of file deletions.
  - '?': other file changes.
  - LOCAL: this indicates these changes are in a local branch which is not pushed and remote-tracked yet.
- **Modified/Last Fetch**: This is a freshness indicator. Information in this line is based on the time the local repository was synchronized.

Here is an example:
```
Repository  Current branch  Status             Modified/Last Fetch
=========== =============== ================== ===================
API         develop                            2018-08-15 18:10
DllViewer   master                             2018-08-15 18:13
GitTools    doc             +0 ~1 -0           3 minutes ago
KLOC        testability     +0 ~5 -0 ?1 LOCAL  2018-08-18 05:09
```

### Usage:
```
GitT Status [-F|-Fetch] [-?|...]
```
### Arguments:
- **Fetch**: Fetches every repository immediately.
- **Help**: Displays this command's help text. All alternatives: ?, -?, /?, -h, -H, /h, /H, -help, --help


## Components

Discovers nuget packages in all local repositories. If the `-R` (references) switch is on, the referenced, otherwise the emitted packages are listed. See examples:

View components:
```
PS C:\Projects\github\MyRepos> GitT Components
COMPONENTS
Component.Id                   Version        
============================== ========
MyComponent                    1.0.1          
...
```
The tool discovers the emitted packages in *.nuspec files and *.csproj files (in case of .net standard or .net core projects) in all repositories in the container in any depth. The list contains the package versions from the local disk. The -n (or -nuget) argument adds a column to the list with the latest published version. If this cell of a component is empty, the package has not been released yet.
> Warning. The -n (-nuget) option may make the tool run significantly slower.

View released components:
```
PS C:\Projects\github\MyRepos> GitT Components -n
COMPONENTS
Component.Id                   Version  nuget.org
============================== ======== ==========
MyLoaclComponent               1.0.1 
MyComponent                    1.0.1    1.0.0
...
```

Not only the emitted but the referenced components can be displayed too. The list is grouped by projects. The first line of a group shows the project name and the relative path of it's container. Subsequent lines contain the referenced nuget packages' names and versions. This list can be long so it can be filtered by a simple prefix.

View references filtered by a prefix:
```
PS C:\Projects\github\MyRepos> GitT Components -r -p "SenseNet.Tools"
REFERENCES
GetApi - API\src\GetApi
  SenseNet.Tools                                     2.1.1
GitT - GitTools\src\GitT
  NuGet.Core                                         2.14.0
  SenseNet.Tools                                     3.1.0
  ...
```

### Usage:
```
GitT Components [-D|-Diff|-Differences] [-N|-Nuget] [-P|-Prefix <prefix>] [-R|-Ref|-Refs|-References] [-?|...]
GitT Components -G [-P <prefix>]
GitT Components -RSIM [-Source <NuGet V3 URL or package directory>]
```

### Arguments:

- **Differences**: Lists packages that are different from the emitted package. Can be used only with reference.
- **Nuget**: Fetches every emitted component version from nuget.org.
- **Prefix** (followed by a text between quotation marks): Lists only packages whose identifier begins with this prefix.
- **References** lists the packages and projects referenced by each project.
- **Graph** (`-G`) shows reverse package and project references, followed by repository dependencies.
- **SimulateRelease** (`-RSIM`, `-RS`, `-SR`) plans releases for whole repositories.
- **Help**: Displays this command's help text. All alternatives: ?, -?, /?, -h, -H, /h, /H, -help, --help

### Planning a release

Run the command from a repository root or the directory containing the repositories. It prints a plan without editing projects, building packages or publishing anything.

```powershell
GitT Components -RSIM
GitT Components -RSIM -Source "D:\Packages"
```

By default the command queries nuget.org for the discovered package IDs. Use `-Source` to select an HTTPS NuGet V3 service index or an existing local NuGet feed. Choose the actual publication destination. An empty directory simulates a feed with no published packages. The planner checks the exact target version, including older releases. A failed lookup blocks the affected repository.

GitTools treats an SDK project as a package producer when it enables `GeneratePackageOnBuild` or `PackAsTool`. The SDK defaults for `IsPackable`, package ID and version alone do not indicate a release. Explicit `IsPackable=false` or `IsPublishable=false` excludes the project, including its associated `.nuspec`. Other projects participate in the release build only when a package depends on them.

`-RSIM` reads a `.nuspec` only when a package producer explicitly selects it through the `NuspecFile` property. It ignores standalone files and `<None Include="...nuspec" />` entries. A missing or malformed file selected by a producer blocks its release.

The local version sets the target. For example, both `1.3.0` and `1.3.0-rc.2` target `1.3.0`. The numeric core must contain three SemVer numbers. Everything from the first hyphen onward is removed, with no automatic increment. Use a valid SemVer suffix for intermediate NuGet packages. Migrate old four-part versions explicitly before planning.

| Local version | Is the final target published? | Action |
|---|---|---|
| `1.3.0` | No | Publish `1.3.0` |
| `1.3.0` | Yes | Already published |
| `1.3.0-rc.2` | No | Finalize and publish `1.3.0` |
| `1.3.0-rc.2` | Yes | Resolve the version conflict |

The workflow groups repositories into dependency stages. Repositories in the same stage can proceed independently. The summary uses `[BLOCKED by Libraries]` when a step must wait for the Libraries release. Check the named releases and required package versions in the target feed before proceeding.

Each count shows the packages to release in that step out of all packages in the repository. For example, `(3/5, 1 needs a new target)` means three packages require a release and one of those three still needs a version. Invalid or unverified versions appear separately as `unresolved` and count only toward the total.

Each step lists its warnings and numbered tasks. Local work such as fixing an invalid version or choosing an unpublished target can start immediately. After addressing warnings, rerun the simulation with the same source to confirm the full set of packages before publication. A dependency cycle and the repositories waiting on it remain unscheduled until the cycle is resolved.

Each release covers the whole repository. Finalize the target versions, update references, and follow the build and pack order. A package needed by another project in the same repository can be staged in a temporary local feed. Test the result, publish the listed packages together and verify the entire release. Already published versions are excluded from the upload list.

A repository can appear again with zero packages to release, for example `Libraries (0/5)`. A library repository may also contain an application that uses a plugin built against the new library. Release the library first, then the plugin. Once the plugin is available, update the application, restore, build, test and commit the changed references in the library repository. RSIM only describes the commit.

This applies to projects outside the package build when their package provider depends directly or indirectly on the project's repository. Shared version files are listed once. Verify the provider's release before applying the commit. Save the workflow before publishing so the final updates remain available after the feed changes.

```text
RELEASE WORKFLOW
Release each repository as a unit. Independent releases can run in parallel.
Package counts show how many to release out of the repository total.
  Stage 1  Libraries (1/1)
  Stage 2  Clients (1/1) [BLOCKED by Libraries]

STAGE 1  Libraries
  1. Prepare the final package versions
     Acme.Core  1.3.0-rc.2 -> 1.3.0  Core\Core.csproj
  2. Build and pack in this order
     Build Core\Core.csproj
     Pack Acme.Core
  3. Run the repository tests and check the package versions and dependencies.
  4. Publish these packages together
     Acme.Core 1.3.0
  5. Verify every published version in the target feed before starting dependent releases.

STAGE 2  Clients
  1. Verify prerequisite releases in the target feed
     Libraries  Acme.Core 1.3.0
  2. Prepare the final package versions
     Acme.Client  2.0.1 (unchanged)  Client\Client.csproj
  3. Update dependency versions
     Client\Client.csproj  Acme.Core  1.2.3 -> 1.3.0
  4. Build and pack in this order
     Build Client\Client.csproj
     Pack Acme.Client
  5. Run the repository tests and check the package versions and dependencies.
  6. Publish these packages together
     Acme.Client 2.0.1
  7. Verify every published version in the target feed before starting dependent releases.
```

For a repository being released, simple internal package references are advanced to pending targets. Explicit pins and ranges may keep an available version. A public SDK project reference to another packable project also establishes a package dependency. Private project references affect the build order only. Other consumers are listed for review. A changed package that is already published needs a new local target.

Both `-G` and `-RSIM` use the installed .NET SDK to evaluate trusted SDK projects with `dotnet msbuild` in Release configuration. They also read `.nuspec` and `packages.config` files. Use an SDK supporting MSBuild's `-getProperty` and `-getItem` options. Keep simulation separate from `-D`, `-G`, `-R` and `-P`.

The command returns 0 when it generates a workflow, including an empty workflow or one with warnings. Check the warnings and prerequisites before publishing. Execution failures return 1 and invalid option combinations return 2.
