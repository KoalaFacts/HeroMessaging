using System.Xml.Linq;

namespace HeroMessaging.Architecture.Tests;

/// <summary>
/// Guard tests enforcing Central Package Management (CPM) and solution completeness.
/// </summary>
public sealed class CentralPackageManagementTests
{
    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "HeroMessaging.slnx")) &&
                File.Exists(Path.Combine(current.FullName, "Directory.Packages.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing HeroMessaging.slnx and Directory.Packages.props starting from {AppContext.BaseDirectory}.");
    }

    private static bool IsUnderDirectory(string fullPath, string directoryPath)
    {
        var normalizedDir = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInBuildOutputDirectory(string relativePath)
    {
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s =>
            string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void RootDirectoryPackagesProps_EnablesCentralManagementAndTransitivePinning()
    {
        var root = FindRepositoryRoot();
        var propsPath = Path.Combine(root, "Directory.Packages.props");
        var document = XDocument.Load(propsPath);

        var manageCentrally = document.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "ManagePackageVersionsCentrally")?.Value;
        var transitivePinning = document.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "CentralPackageTransitivePinningEnabled")?.Value;

        Assert.True(
            string.Equals(manageCentrally, "true", StringComparison.OrdinalIgnoreCase),
            $"ManagePackageVersionsCentrally must be 'true' in {propsPath}, found '{manageCentrally ?? "<missing>"}'.");
        Assert.True(
            string.Equals(transitivePinning, "true", StringComparison.OrdinalIgnoreCase),
            $"CentralPackageTransitivePinningEnabled must be 'true' in {propsPath}, found '{transitivePinning ?? "<missing>"}'.");
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void ProjectsAndProps_DoNotSpecifyInlinePackageVersionsOutsideOptOut()
    {
        var root = FindRepositoryRoot();
        var nativeAotOptOutDir = Path.Combine(root, "tests", "NativeAotConsumer");

        var filesToCheck = new List<string>();
        var rootBuildProps = Path.Combine(root, "Directory.Build.props");
        if (File.Exists(rootBuildProps))
        {
            filesToCheck.Add(rootBuildProps);
        }

        var rootBuildTargets = Path.Combine(root, "Directory.Build.targets");
        if (File.Exists(rootBuildTargets))
        {
            filesToCheck.Add(rootBuildTargets);
        }

        foreach (var folder in new[] { "src", "tests", "benchmarks" })
        {
            var folderPath = Path.Combine(root, folder);
            if (!Directory.Exists(folderPath))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                var fileName = Path.GetFileName(file);
                if (!fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(fileName, "Directory.Build.props", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(fileName, "Directory.Build.targets", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(fileName, "Directory.Packages.props", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(root, file);
                if (IsInBuildOutputDirectory(relative) || IsUnderDirectory(file, nativeAotOptOutDir))
                {
                    continue;
                }

                filesToCheck.Add(file);
            }
        }

        var violations = new List<string>();
        foreach (var file in filesToCheck.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var document = XDocument.Load(file);
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');

            foreach (var packageRef in document.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
            {
                var include = packageRef.Attribute("Include")?.Value
                    ?? packageRef.Attribute("Update")?.Value
                    ?? "<unknown>";

                if (packageRef.Attribute("Version") is not null)
                {
                    violations.Add($"{relative}: PackageReference '{include}' has inline Version attribute");
                }

                if (packageRef.Elements().Any(e => e.Name.LocalName == "Version"))
                {
                    violations.Add($"{relative}: PackageReference '{include}' has inline <Version> element");
                }

                if (packageRef.Attribute("VersionOverride") is not null ||
                    packageRef.Elements().Any(e => e.Name.LocalName == "VersionOverride"))
                {
                    violations.Add($"{relative}: PackageReference '{include}' uses VersionOverride (manage versions centrally in Directory.Packages.props)");
                }

                if (packageRef.Attribute("Update") is not null)
                {
                    violations.Add($"{relative}: PackageReference '{include}' uses Update attribute (manage versions in Directory.Packages.props)");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Found inline PackageReference version/update entries outside tests/NativeAotConsumer:\n" +
            string.Join('\n', violations));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void SolutionFile_IncludesEverySrcProject()
    {
        var root = FindRepositoryRoot();
        var solutionPath = Path.Combine(root, "HeroMessaging.slnx");
        var document = XDocument.Load(solutionPath);

        var solutionProjects = document.Descendants()
            .Where(e => e.Name.LocalName == "Project")
            .Select(e => e.Attribute("Path")?.Value)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var srcDir = Path.Combine(root, "src");
        var missingProjects = Directory.EnumerateFiles(srcDir, "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(relative => !IsInBuildOutputDirectory(relative))
            .Where(relative => !solutionProjects.Contains(relative))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.True(
            missingProjects.Count == 0,
            "Every project under src/ must be included in HeroMessaging.slnx. Missing:\n" +
            string.Join('\n', missingProjects));
    }
}
