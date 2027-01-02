extern alias ResourcesHost;
extern alias HostMonitoring;

using ResourcesHost::Vigiloom.Resources.AgentPackages;
using System.Net;
using System.Text;
using HostMonitoring::Vigiloom.HostMonitoring.Application;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class GitHubAgentReleasesTests
{
    [TestMethod]
    public async Task ListsOnlyPublishedAgentReleasesAndDistinguishesPreview()
    {
        using HttpClient client = new(new ReleasesHandler()) { BaseAddress = new("https://api.github.com/") };
        Contracts.Agent.AgentReleasePage page = await new GitHubAgentReleases(client).GetAsync(1, CancellationToken.None);
        Assert.HasCount(2, page.Items);
        Assert.AreEqual("1.0.0", page.Items[0].Version);
        Assert.IsFalse(page.Items[0].Preview);
        Assert.AreEqual("1.1.0-preview.1", page.Items[1].Version);
        Assert.IsTrue(page.Items[1].Preview);
        Assert.HasCount(2, page.Items[0].Assets);
        Assert.IsFalse(page.Items[0].Assets[0].IsInstaller);
        Assert.IsTrue(page.Items[1].Assets.Single().IsInstaller);
        Assert.AreEqual("linux-x64-compat", page.Items[1].Assets.Single().RuntimeIdentifier);
        Contracts.Agent.AgentReleaseAsset asset = page.Items[0].Assets.First();
        Assert.AreEqual("win-x64-compat", page.Items[0].Assets.Last().RuntimeIdentifier);
        Assert.AreEqual("vigiloom-agent-linux-x64-compat.tar.gz", GitHubAgentReleases.InstallerName("linux-x64-compat"));
        Assert.AreEqual("win-x64", asset.RuntimeIdentifier);
        Assert.AreEqual(new string('a', 64), asset.Sha256);
    }

    private sealed class ReleasesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("/repos/ChengYen-Tang/Vigiloom/releases?per_page=100&page=1", request.RequestUri!.PathAndQuery);
            const string json = """
                [{"tag_name":"agent-v1.0.0","draft":false,"prerelease":false,"assets":[
                 {"name":"vigiloom-agent-win-x64.zip","size":2048,"digest":"sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"},
                 {"name":"agent-win-x64.zip","id":42,"size":1024,"digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
                 {"name":"agent-win-x64-compat.zip","id":43,"size":1024,"digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
                 {"name":"agent-win-x64-other.zip","id":44,"size":1024,"digest":"sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"}]},
                 {"tag_name":"agent-v1.1.0-preview.1","draft":false,"prerelease":true,"assets":[
                 {"name":"vigiloom-agent-linux-x64-compat.tar.gz","size":4096,"digest":"sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"},
                 {"name":"vigiloom-agent-linux-x64.zip","size":1024,"digest":"sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"}]},
                 {"tag_name":"server-v1.0.0","draft":false,"prerelease":false},
                 {"tag_name":"agent-v2.0.0","draft":true,"prerelease":true}]
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
