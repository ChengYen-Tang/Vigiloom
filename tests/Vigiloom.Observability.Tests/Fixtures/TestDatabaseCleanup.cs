using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests.Fixtures;

[TestClass]
public static class TestDatabaseCleanup
{
    [AssemblyCleanup]
    public static async Task Cleanup()
    {
        await ReusableServiceDatabase.DisposeAsync();
        SqlTestDatabase.CompleteRun();
    }
}
