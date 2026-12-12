using System.Xml.Linq;

namespace Vigiloom.Architecture.Tests;

[TestClass]
public sealed class ProjectBoundaryTests
{
    [TestMethod]
    public void BrowserDoesNotReferenceServerOrInfrastructureProjects()
    {
        string root = RepositoryRoot();
        XDocument project = XDocument.Load(Path.Combine(root, "src", "Hosts", "Vigiloom.Web.Client", "Vigiloom.Web.Client.csproj"));
        string[] references = project.Descendants("ProjectReference")
            .Select(x => Path.GetFileNameWithoutExtension(x.Attribute("Include")!.Value.Replace('\\', '/')))
            .ToArray();
        Assert.AreSequenceEqual(new[] { "Vigiloom.Contracts" }, references, SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public void SolutionDoesNotReferenceLegacyModules()
    {
        XDocument solution = XDocument.Load(Path.Combine(RepositoryRoot(), "Vigiloom.slnx"));
        Assert.DoesNotContain(x => x.Attribute("Path")!.Value.StartsWith("src/Modules/", StringComparison.OrdinalIgnoreCase),
            solution.Descendants("Project"));
    }

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Vigiloom.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Vigiloom solution not found.");
    }
}
