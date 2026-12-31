using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HeroMessaging.Architecture.Tests;

/// <summary>
/// Guard tests enforcing immutable version pinning across GitHub Actions workflows,
/// container images, global/local .NET tools, SDK/Node runtimes, and NuGet manifests.
/// </summary>
public sealed partial class SupplyChainPinningTests
{
    [GeneratedRegex(@"@[0-9a-f]{40}(\s+#.*)?$")]
    private static partial Regex ActionShaRegex();

    [GeneratedRegex(@"@sha256:[0-9a-f]{64}(\s+#.*)?$")]
    private static partial Regex ImageDigestRegex();

    [GeneratedRegex(@"@sha256:[0-9a-f]{64}")]
    private static partial Regex InlineImageDigestRegex();

    [GeneratedRegex(@"^[^@\s]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex AnchoredImageDigestRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex ExactSemVerRegex();

    [GeneratedRegex(@"--version\s+\d+\.\d+\.\d+(?=\s|$|[""';&|])")]
    private static partial Regex DotnetToolVersionRegex();

    [GeneratedRegex(@"new\s+(PostgreSqlBuilder|MsSqlBuilder|RabbitMqBuilder|ContainerBuilder)\s*\(([^)]*)\)|\.WithImage\s*\(([^)]*)\)")]
    private static partial Regex TestcontainerImageRegex();

    [GeneratedRegex(@"""([^""]*)""")]
    private static partial Regex QuotedStringLiteralRegex();

    [GeneratedRegex(@"const\s+string\s+\w+\s*=\s*""([^""]+)""")]
    private static partial Regex StringConstRegex();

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
            $"Could not locate repository root starting from {AppContext.BaseDirectory}.");
    }

    private static IEnumerable<string> GetWorkflowFiles(string root)
    {
        var workflowsDir = Path.Combine(root, ".github", "workflows");
        return Directory.EnumerateFiles(workflowsDir, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(workflowsDir, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void Workflows_PinAllExternalActionsToFullCommitSha()
    {
        var root = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var file in GetWorkflowFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith('#')) continue;

                var match = Regex.Match(trimmed, @"^(?:-\s*)?uses:\s*(.+)$");
                if (!match.Success) continue;

                var target = match.Groups[1].Value.Trim().Trim('"', '\'');
                if (target.StartsWith("./", StringComparison.Ordinal)) continue;

                if (!ActionShaRegex().IsMatch(target))
                {
                    violations.Add($"{relative}:{i + 1}: unpinned action '{target}'");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "All external GitHub Actions must be pinned to a full 40-char commit SHA:\n" + string.Join('\n', violations));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void Workflows_PinAllContainerImagesToSha256Digest()
    {
        var root = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var file in GetWorkflowFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith('#')) continue;

                var match = Regex.Match(trimmed, @"^image:\s*(.+)$");
                if (!match.Success) continue;

                var image = match.Groups[1].Value.Trim().Trim('"', '\'');
                if (!ImageDigestRegex().IsMatch(image))
                {
                    violations.Add($"{relative}:{i + 1}: unpinned container image '{image}'");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "All workflow container images must be pinned to a SHA-256 digest:\n" + string.Join('\n', violations));
    }

    private static string UnquoteMatched(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') ||
             (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void Workflows_PinAllDotnetToolInstallsWithExplicitVersion()
    {
        var root = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var file in GetWorkflowFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith('#')) continue;

                var hashIdx = trimmed.IndexOf('#');
                if (hashIdx >= 0) trimmed = trimmed[..hashIdx].TrimEnd();

                foreach (var segment in trimmed.Split(["||", "&&", ";", "|"], StringSplitOptions.None))
                {
                    var command = segment.Trim();
                    if ((command.Contains("dotnet tool install", StringComparison.Ordinal) ||
                         command.Contains("dotnet tool update", StringComparison.Ordinal)) &&
                        !DotnetToolVersionRegex().IsMatch(command))
                    {
                        violations.Add($"{relative}:{i + 1}: unpinned dotnet tool command '{command}'");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "All dotnet tool install/update commands must specify --version X.Y.Z:\n" + string.Join('\n', violations));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void Workflows_PinAllDotnetAndNodeVersionsToExactRelease()
    {
        var root = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var file in GetWorkflowFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            var inDotnetBlock = false;
            var blockIndent = 0;
            var blockStartLine = 0;
            var blockHasEntries = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

                var indent = line.Length - line.TrimStart().Length;
                if (inDotnetBlock)
                {
                    if (indent > blockIndent)
                    {
                        blockHasEntries = true;
                        if (!ExactSemVerRegex().IsMatch(UnquoteMatched(trimmed)))
                        {
                            violations.Add($"{relative}:{i + 1}: non-exact dotnet-version '{trimmed}'");
                        }
                        continue;
                    }

                    if (!blockHasEntries)
                    {
                        violations.Add($"{relative}:{blockStartLine}: empty dotnet-version block");
                    }
                    inDotnetBlock = false;
                }

                if (Regex.IsMatch(trimmed, @"^dotnet-version:\s*\|[-+]?(\s+#.*)?$"))
                {
                    inDotnetBlock = true;
                    blockIndent = indent;
                    blockStartLine = i + 1;
                    blockHasEntries = false;
                    continue;
                }

                var dotnetMatch = Regex.Match(trimmed, @"^dotnet-version:\s*(.+)$");
                if (dotnetMatch.Success)
                {
                    var dotnetValue = dotnetMatch.Groups[1].Value;
                    var hashIdx = dotnetValue.IndexOf('#');
                    if (hashIdx >= 0) dotnetValue = dotnetValue[..hashIdx];
                    dotnetValue = UnquoteMatched(dotnetValue.Trim());
                    if (!ExactSemVerRegex().IsMatch(dotnetValue))
                    {
                        violations.Add($"{relative}:{i + 1}: non-exact dotnet-version '{dotnetMatch.Groups[1].Value.Trim()}'");
                    }
                    continue;
                }

                var nodeMatch = Regex.Match(trimmed, @"^node-version:\s*(.+)$");
                if (nodeMatch.Success)
                {
                    var nodeVersion = UnquoteMatched(nodeMatch.Groups[1].Value.Trim());
                    if (!ExactSemVerRegex().IsMatch(nodeVersion))
                    {
                        violations.Add($"{relative}:{i + 1}: non-exact node-version '{nodeVersion}'");
                    }
                }
            }

            if (inDotnetBlock && !blockHasEntries)
            {
                violations.Add($"{relative}:{blockStartLine}: empty dotnet-version block");
            }
        }

        Assert.True(
            violations.Count == 0,
            "All workflow dotnet-version and node-version entries must use exact major.minor.patch versions:\n" + string.Join('\n', violations));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void Testcontainers_PinAllContainerImagesToSha256Digest()
    {
        var root = FindRepositoryRoot();
        var violations = new List<string>();

        var sharedFile = Path.Combine(root, "tests", "Shared", "TestContainerImages.cs");
        Assert.True(File.Exists(sharedFile), $"Expected shared image manifest at {sharedFile}.");

        var sharedContent = File.ReadAllText(sharedFile);
        var constants = StringConstRegex().Matches(sharedContent);
        Assert.NotEmpty(constants);
        foreach (Match constant in constants)
        {
            var value = constant.Groups[1].Value;
            if (!AnchoredImageDigestRegex().IsMatch(value))
            {
                violations.Add($"tests/Shared/TestContainerImages.cs: unpinned image constant '{value}'");
            }
        }

        var testsDir = Path.Combine(root, "tests");
        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                relative.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            foreach (Match match in TestcontainerImageRegex().Matches(content))
            {
                var arg = (match.Groups[2].Success && match.Groups[2].Value.Length > 0
                    ? match.Groups[2].Value
                    : match.Groups[3].Value).Trim();

                if (arg.Length == 0)
                {
                    violations.Add($"{relative}: parameterless container builder '{match.Value}' relies on implicit default image");
                }
                else
                {
                    var literals = QuotedStringLiteralRegex().Matches(arg);
                    var hasUnpinnedLiteral = literals.Cast<Match>()
                        .Any(l => !AnchoredImageDigestRegex().IsMatch(l.Groups[1].Value));

                    if (hasUnpinnedLiteral ||
                        (!arg.Contains("TestContainerImages.", StringComparison.Ordinal) &&
                         !InlineImageDigestRegex().IsMatch(arg)))
                    {
                        violations.Add($"{relative}: unpinned Testcontainers image '{match.Value}'");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "All Testcontainers images must reference TestContainerImages or an @sha256 digest:\n" + string.Join('\n', violations));
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void DirectoryPackagesProps_PinAllNuGetVersionsWithoutWildcardsOrRanges()
    {
        var root = FindRepositoryRoot();
        var propsPath = Path.Combine(root, "Directory.Packages.props");
        var document = XDocument.Load(propsPath);
        var violations = new List<string>();

        foreach (var packageVersion in document.Descendants().Where(e => e.Name.LocalName == "PackageVersion"))
        {
            var id = packageVersion.Attribute("Include")?.Value ?? "<unknown>";
            var version = packageVersion.Attribute("Version")?.Value ?? string.Empty;
            if (version.Length == 0 || version.IndexOfAny(['*', '[', ']', '(', ')']) >= 0)
            {
                violations.Add($"Directory.Packages.props: PackageVersion '{id}' uses non-pinned version '{version}'");
            }
        }

        Assert.True(
            violations.Count == 0,
            "All PackageVersion entries must be exact pinned versions:\n" + string.Join('\n', violations));
    }
}
