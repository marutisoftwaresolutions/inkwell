using System.Diagnostics;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// What sits at the top of the repository is a short, known list. A 63 KB scratch image was flagged in
/// the v1.1.0 pre-publish sweep and published anyway, because the sweep was a note and not a check.
/// This asks git which top-level entries it tracks or would add, and fails on any that is not listed
/// here: a new top-level file is added to the list on purpose or it does not go in.
/// </summary>
public class RepositoryRootTests
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        // folders
        ".github", "Blog.Core", "Blog.Infrastructure", "Blog.Tests", "Blog.Web", "DBScripts", "docker",
        // files
        ".dockerignore", ".env.example", "Blog.slnx", "Directory.Build.props", "Dockerfile", "docker-compose.yml",
        "nuget.config", "LICENSE", "README.md", "CHANGELOG.md", "RELEASE_NOTES.md", "SECURITY.md",
        "CONTRIBUTING.md", "CODE_OF_CONDUCT.md",
    };

    private readonly ITestOutputHelper _out;
    public RepositoryRootTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void The_repository_root_holds_only_the_listed_files_and_folders()
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        var paths = GitLsFiles(root);
        if (paths is null) { _out.WriteLine("Not a git checkout, or git is not installed; skipping."); return; }

        // Tracked files and files git would add (not ignored). A tracked file already deleted from disk
        // is on its way out and is not counted.
        var top = paths.Where(p => File.Exists(Path.Combine(root, p)))
                       .Select(p => p.Split('/')[0])
                       .Distinct(StringComparer.Ordinal)
                       .OrderBy(p => p, StringComparer.Ordinal)
                       .ToList();
        Assert.True(top.Count >= 10, "git listed almost nothing; the check did not run against the repository.");

        var unexpected = top.Where(p => !Allowed.Contains(p)).ToList();
        Assert.True(unexpected.Count == 0,
            "At the repository root and not on the allowed list in RepositoryRootTests: " + string.Join(", ", unexpected) +
            ". Delete it, move it, ignore it, or add it to the list if it is meant to be published.");
    }

    [Fact]
    public void Packages_restore_from_the_feed_that_carries_advisory_data()
    {
        // The older v2 address restores the same packages but reports no advisories, so the
        // vulnerable-package check said "none" on a developer machine while the build server listed eight.
        var config = XDocument.Load(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "nuget.config"));
        var sources = config.Root!.Element("packageSources")!;
        Assert.Equal("clear", sources.Elements().First().Name.LocalName);
        var add = Assert.Single(sources.Elements("add"));
        Assert.Equal("https://api.nuget.org/v3/index.json", add.Attribute("value")!.Value);

        var root = ListingHeadingSourceTests.RepoRoot();
        Assert.Contains("nuget.config", File.ReadAllText(Path.Combine(root, "Dockerfile")));
        Assert.Contains("--vulnerable --include-transitive", File.ReadAllText(Path.Combine(root, "CONTRIBUTING.md")));
    }

    private static List<string>? GitLsFiles(string root)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return null;
        try
        {
            var info = new ProcessStartInfo("git", "ls-files --cached --others --exclude-standard")
            {
                WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            using var git = Process.Start(info)!;
            var lines = new List<string>();
            while (git.StandardOutput.ReadLine() is { } line)
                if (line.Length > 0) lines.Add(line.Trim('"'));
            git.WaitForExit(30_000);
            return git.ExitCode == 0 ? lines : null;
        }
        catch (Exception) { return null; }
    }
}
