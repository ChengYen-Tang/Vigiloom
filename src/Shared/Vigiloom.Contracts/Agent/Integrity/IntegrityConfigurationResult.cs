namespace Vigiloom.Contracts.Agent.Integrity;

public enum IntegrityConfigurationStatus { Success, NotFound, Conflict, LimitReached }

public sealed record IntegrityConfigurationResult(IntegrityConfigurationStatus Status, IntegrityScopeView? Scope = null);
