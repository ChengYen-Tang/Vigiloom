using NetPace.Core;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Network.Application.SpeedTests;

namespace Vigiloom.Network.Tests;

// Supplies deterministic synthetic upload samples for tests of the probe's
// state handling; real uploads use ContinuousSpeedUpload.
internal static class SpeedProbeTestFactory
{
    internal static SpeedtestNetProbe Create(ISpeedTestService service, int targetMilliseconds = SpeedtestNetProbe.DefaultTargetMilliseconds)
    {
        return new(service, targetMilliseconds, async (server, lease, update, token) =>
        {
            using CancellationTokenSource phase = CancellationTokenSource.CreateLinkedTokenSource(token);
            phase.CancelAfter(TimeSpan.FromSeconds(SpeedtestNetProbe.PhaseDeadlineSeconds(lease.TimeoutSeconds)));
            List<(long Bytes, long Milliseconds)> samples = new();
            long bytes = 0, elapsed = 0;
            int failures = 0;
            long limit = Math.Max(1, lease.MaxMiB / 2) * 1024L * 1024L;
            for (int batch = 1; batch <= 256 && elapsed < targetMilliseconds && bytes < limit; batch++)
            {
                SpeedTestResult sample;
                try { sample = await service.GetUploadSpeedAsync(server, phase.Token); }
                catch (OperationCanceledException) when (phase.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return (bytes, elapsed, failures + 1, true);
                }
                long transferred = Math.Max(0, sample.BytesProcessed);
                long duration = Math.Max(0, sample.ElapsedMilliseconds);
                bytes += transferred;
                elapsed += duration;
                failures += sample.RequestsFailed;
                if (sample.RequestsSucceeded == 0 || sample.ElapsedMilliseconds < 0 || transferred == 0)
                {
                    failures++;
                    break;
                }
                if (duration > 0)
                {
                    samples.Add((transferred, duration));
                    update(SpeedMeasurementMath.CalculateTrimmedRate(samples));
                }
            }
            return (bytes, elapsed, failures, false);
        });
    }
}
