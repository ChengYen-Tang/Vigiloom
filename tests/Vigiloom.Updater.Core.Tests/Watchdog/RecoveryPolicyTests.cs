using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Updater.Core.Watchdog;

namespace Vigiloom.Updater.Core.Tests.Watchdog;

[TestClass]
public sealed class RecoveryPolicyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly ServiceObservation Running = new(ServiceState.Running, 21);
    private static readonly ServiceObservation Crashed = new(ServiceState.Failed, ExitCode: 1067);
    private static readonly AgentPulse Healthy = new(21, "1.2.0", Start, Start, 30, Start, Start,
        "Accepted", Start, Start, "Delivered", 0.1, 1024, false);

    [TestMethod]
    public void ServerConfirmationOnlyCapturesEvidenceForTheSameStalledProcess()
    {
        Observation observation = new(Start.AddMinutes(4), AgentCondition.Unknown, Running, Healthy, 0, false, false);
        DeliveryReceipt receipt = new([], null, IncidentSpool.Sample(observation));
        Observation confirmed = receipt.ForCapture(observation);
        Assert.AreEqual(AgentCondition.Unresponsive, confirmed.Condition);
        Assert.IsFalse(confirmed.RestartRequested);
        Assert.AreEqual(AgentCondition.Unknown, receipt.ForCapture(observation with { At = observation.At.AddMinutes(1) }).Condition);
        Assert.AreEqual(AgentCondition.Unknown, receipt.ForCapture(observation with { Pulse = Healthy with { RecordedAt = observation.At } }).Condition);
        Assert.AreEqual(AgentCondition.Maintenance, receipt.ForCapture(observation with { Condition = AgentCondition.Maintenance }).Condition);
    }

    [TestMethod]
    public void NoRecoveryForPlannedStopsMissingOrStaleEvidenceAndRemoteErrors()
    {
        RecoveryPolicy policy = new(RecoveryBudget.Empty);
        DateTimeOffset now = Start.AddMinutes(10);
        void Verify(AgentCondition expected, ServiceObservation sample, AgentPulse? pulse, bool maintenance = false)
        {
            Assert.AreEqual(expected, policy.Observe(now, sample, pulse, maintenance));
            Assert.IsFalse(policy.RestartDue);
        }
        Verify(AgentCondition.Stopped, new(ServiceState.Stopped), Healthy);
        Verify(AgentCondition.Maintenance, Crashed, null, true);
        Verify(AgentCondition.Failed, Crashed with { OperatingSystemRecovers = true }, null);
        Verify(AgentCondition.Unknown, Running, null);
        Verify(AgentCondition.Unknown, Running, Healthy);
        Verify(AgentCondition.Unknown, Running, Healthy with { RecordedAt = now, ProcessId = 42 });
        Verify(AgentCondition.Unknown, Running, Healthy with { RecordedAt = now.AddDays(1) });
        Verify(AgentCondition.Transitioning, Running, Healthy with { Stopping = true });
        Verify(AgentCondition.GatewayUnavailable, Running, Healthy with
            { RecordedAt = now, HeartbeatAttempt = now, HeartbeatResult = "HttpRequestException" });
    }

    [TestMethod]
    public void ServiceRecoveryIgnoresDelaysAndExplicitNoActions()
    {
        Assert.IsFalse(RecoveryActions.Configured([]));
        Assert.IsFalse(RecoveryActions.Configured([0, 5000, 0, 30000, 0, 30000]));
        Assert.IsTrue(RecoveryActions.Configured([0, 0, 1, 30000, 0, 0]));
    }

    [TestMethod]
    public void StaleFileAloneDoesNotTriggerRecoveryButLivePulseWithStalledWorkerDoes()
    {
        RecoveryPolicy policy = new(RecoveryBudget.Empty);
        Assert.AreEqual(AgentCondition.Running, policy.Observe(Start, Running, Healthy, false));
        Assert.AreEqual(AgentCondition.Unknown, policy.Observe(Start.AddSeconds(91), Running, Healthy, false));
        Assert.IsFalse(policy.RestartDue);
        DateTimeOffset later = Start.AddMinutes(4);
        Assert.AreEqual(AgentCondition.HeartbeatStalled, policy.Observe(later, Running, Healthy with { RecordedAt = later }, false));
        Assert.IsTrue(policy.RestartDue);
        Assert.AreEqual(AgentCondition.Unknown, policy.Observe(later, Running with { ProcessId = 22 }, Healthy, false));
        Assert.IsFalse(policy.RestartDue);
    }

    [TestMethod]
    public void RecoveryPausesOnFourthCrashAndResetsOnlyAfterStableRun()
    {
        RecoveryPolicy policy = new(RecoveryBudget.Empty);
        bool Due(int seconds)
        {
            policy.Observe(Start.AddSeconds(seconds), Crashed, null, false);
            return policy.RestartDue;
        }
        Assert.IsTrue(Due(0));
        policy.ReserveAttempt(Start);
        Assert.IsFalse(Due(1));
        Assert.IsFalse(Due(30));
        Assert.IsTrue(Due(31));
        policy.ReserveAttempt(Start.AddSeconds(31));
        Assert.IsFalse(Due(32));
        Assert.IsFalse(Due(151));
        Assert.IsTrue(Due(152));
        policy.ReserveAttempt(Start.AddSeconds(152));
        Assert.IsFalse(Due(153));
        Assert.IsTrue(policy.Budget.Paused);
        Assert.IsFalse(Due(1800));
        for (int minute = 31; minute <= 61; minute++)
        {
            DateTimeOffset now = Start.AddMinutes(minute);
            policy.Observe(now, Running, Healthy with { RecordedAt = now, HeartbeatAttempt = now, HeartbeatAccepted = now }, false);
            Assert.AreEqual(minute < 61, policy.Budget.Paused);
        }
        Assert.IsTrue(Due(3700));
    }
}
