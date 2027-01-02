namespace Vigiloom.Contracts.Agent.Diagnostics;

public enum AgentCondition
{
    Unknown,
    Running,
    Stopped,
    Failed,
    Transitioning,
    Unresponsive,
    HeartbeatStalled,
    GatewayUnavailable,
    Maintenance
}
