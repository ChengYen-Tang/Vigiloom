namespace Vigiloom.Operations.Retention;

public sealed class RemoteDashboardAuditRetention(HttpClient client)
    : RemoteAuditRetention(client, "internal/v1/dashboard-audit/retention/");
