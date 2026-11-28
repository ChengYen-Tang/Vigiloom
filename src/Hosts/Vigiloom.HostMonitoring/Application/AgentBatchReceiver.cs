namespace Vigiloom.HostMonitoring.Application;

internal static class AgentBatchReceiver { public const long MaximumRetainedBytesPerAgent = 4L * 1024 * 1024 * 1024; public const int MaximumRetainedBatchesPerAgent = 1_000_000; }
