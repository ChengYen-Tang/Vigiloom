namespace Vigiloom.Contracts.Agent.Security;

public sealed record YaraRule(Guid Id, string Name, string? Source, string Version, string? Rules = null);
public sealed record YaraRuleInput(string Name, string Rules, string? Source, Guid Actor, Guid? Id = null, string? Version = null);
public sealed record YaraScope(Guid Id, string Root, Guid? RuleId, string Version);
public sealed record YaraBinding(Guid ScopeId, string Version, Guid? RuleId, Guid Actor);
public sealed record YaraQuickScan(RegisteredAgentIdentity Identity, Guid RuleId, string Path, bool Directory, Guid Actor);
