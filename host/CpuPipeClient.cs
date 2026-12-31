using System.IO.Pipes;
using System.Security.Principal;

namespace NostromoInfoPanel;

/// <summary>Receives CPU temperature and power from the sensor service, reconnecting if it goes away.</summary>
internal sealed class CpuPipeClient : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly CpuReading Unavailable = new(double.NaN, double.NaN);

    private readonly CancellationTokenSource _closing = new();
    private volatile StrongBox _latest = new(Unavailable);

    public CpuPipeClient() => _ = Task.Run(() => Run(_closing.Token));

    public double? Temperature => InRange(_latest.Value.Temperature, 150);
    public double? Power => InRange(_latest.Value.Power, 2000);

    private async Task Run(CancellationToken closing)
    {
        while (!closing.IsCancellationRequested)
        {
            try
            {
                // Receive only, and don't let whoever owns the pipe act as this user.
                await using var pipe = new NamedPipeClientStream(".", CpuReading.PipeName, PipeDirection.In,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
                await pipe.ConnectAsync(0, closing);
                var bytes = new byte[CpuReading.Size];
                while (true)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing);
                    timeout.CancelAfter(ReadTimeout);
                    await pipe.ReadExactlyAsync(bytes, timeout.Token);
                    _latest = new(CpuReading.FromBytes(bytes));
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException) { }

            _latest = new(Unavailable);
            try { await Task.Delay(RetryDelay, closing); }
            catch (OperationCanceledException) { }
        }
    }

    private static double? InRange(double value, double max) => value > 0 && value < max ? value : null;

    public void Dispose() => _closing.Cancel();

    // A reference swap, so a reader never sees half of an update.
    private sealed record StrongBox(CpuReading Value);
}
