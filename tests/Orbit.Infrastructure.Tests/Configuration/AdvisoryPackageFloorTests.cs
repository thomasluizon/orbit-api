using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Configuration;

public class AdvisoryPackageFloorTests
{
    /// <summary>
    /// The NuGet libraries of https://github.com/advisories/GHSA-jhxf-6qff-p2jg. The test reads the output of a
    /// solution restore.
    /// </summary>
    private static readonly string[] Packages = ["Microsoft.Bcl.Cryptography", "System.Formats.Cbor", "System.Text.Json"];

    [Fact]
    public void NoProjectResolvesAPackageInTheAffectedRange()
    {
        var root = Root();
        var projects = XDocument.Load(Path.Combine(root, "Orbit.slnx"))
            .Descendants("Project")
            .Select(project => project.Attribute("Path")!.Value)
            .ToList();

        var affected = projects.SelectMany(project => Resolved(root, project)
            .Where(IsAffected)
            .Select(library => $"{project}: {library}"));

        projects.Should().NotBeEmpty();
        affected.Should().BeEmpty();
    }

    private static List<string> Resolved(string root, string project)
    {
        var assets = Path.Combine(root, Path.GetDirectoryName(project)!, "obj", "project.assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(assets));
        return document.RootElement.GetProperty("libraries").EnumerateObject().Select(library => library.Name).ToList();
    }

    private static bool IsAffected(string library)
    {
        var parts = library.Split('/');
        if (!Packages.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            return false;

        var version = Version.Parse(parts[1].Split('-')[0]);
        return (version >= new Version(10, 0, 0) && version <= new Version(10, 0, 15))
            || version == new Version(11, 0, 0);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
