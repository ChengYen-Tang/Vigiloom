using Vigiloom.Agent.Hosting;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class ChangeServerCommandTests
{
    [TestMethod]
    public void ChangingServerExtendsOnlyTheMaintenanceRequest()
    {
        using HttpClient verification = ChangeServerCommand.CreateVerificationClient();
        using SocketsHttpHandler regular = AgentHost.CreateHandler();
        Assert.AreEqual(TimeSpan.FromMinutes(4), verification.Timeout);
        Assert.AreEqual(4096L, verification.MaxResponseContentBufferSize);
        Assert.AreEqual(TimeSpan.FromSeconds(10), regular.ConnectTimeout);
    }
}
