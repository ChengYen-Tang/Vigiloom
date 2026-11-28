namespace Vigiloom.Operations.Retention;

public sealed class RemoteIdentityAuditRetention(HttpClient client)
    : RemoteAuditRetention(client, "internal/identity/audit/retention/");
