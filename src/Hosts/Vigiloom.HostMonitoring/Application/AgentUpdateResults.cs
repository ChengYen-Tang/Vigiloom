using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentUpdateResults
{
    internal static bool Same(AgentUpdateReceipt existing, AgentUpdateResult report) =>
        existing.UpdateId == report.UpdateId && existing.Sequence == report.Sequence && existing.Result == report.Result &&
        existing.OccurredAt == report.OccurredAt && existing.RetryAllowed == report.RetryAllowed && existing.Failure == report.Failure;
}
