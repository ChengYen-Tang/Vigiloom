using System.Xml.Linq;

namespace Vigiloom.Architecture.Tests;

[TestClass]
public sealed class ProjectBoundaryTests
{
    [TestMethod]
    public void BrowserDoesNotReferenceServerOrInfrastructureProjects()
    {
        var root = RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src", "Hosts", "Vigiloom.Web.Client", "Vigiloom.Web.Client.csproj"));
        var references = project.Descendants("ProjectReference")
            .Select(x => Path.GetFileNameWithoutExtension(x.Attribute("Include")!.Value.Replace('\\', '/')))
            .ToArray();
        CollectionAssert.AreEquivalent(new[] { "Vigiloom.Contracts" }, references);
    }

    [TestMethod]
    public void SolutionDoesNotReferenceLegacyModules()
    {
        var solution = XDocument.Load(Path.Combine(RepositoryRoot(), "Vigiloom.slnx"));
        Assert.IsFalse(solution.Descendants("Project").Any(x =>
            x.Attribute("Path")!.Value.StartsWith("src/Modules/", StringComparison.OrdinalIgnoreCase)));
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Vigiloom.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Vigiloom solution not found.");
    }
}
