using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NostromoInfoPanel;

/// <summary>
/// Sends CPU temperature and power to connected readers, once a second.
/// This process runs with high privileges, so the pipe is outbound only: there is
/// deliberately no code here that receives anything from a client.
/// </summary>
internal sealed class CpuPipeServer(ILogger<CpuPipeServer> log) : BackgroundService
{
    private const int MaxReaders = 4;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private CpuReading _latest;
    private long _latestTime; // 0 until the first sample
    private int _readers;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        await Task.Yield(); // let the service report "started" before opening the hardware

        // Claim the name first: this fails rather than joining a pipe another program already made.
        var pipes = Enumerable.Range(0, MaxReaders)
            .Select(i => CreatePipe(i == 0 ? PipeOptions.FirstPipeInstance : PipeOptions.None)).ToList();
        try
        {
            // If any part fails, stop them all so the service visibly fails too.
            using var failed = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var work = pipes.Select(p => Serve(p, failed.Token)).Append(Sample(failed.Token)).ToList();
            await Task.WhenAny(work);
            await failed.CancelAsync();
            await Task.WhenAll(work);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            foreach (var pipe in pipes) await pipe.DisposeAsync();
        }
    }

    // One loop reads the hardware, however many readers there are, and rests when there are none.
    private async Task Sample(CancellationToken stopping)
    {
        using var sensors = new RyzenSensors(log);
        while (true)
        {
            // After a failed read the last value stands until it is too old.
            if (Volatile.Read(ref _readers) > 0 && sensors.Read() is { } reading)
                lock (_gate) (_latest, _latestTime) = (reading, Stopwatch.GetTimestamp());
            await Task.Delay(Interval, stopping);
        }
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        while (true)
        {
            // Readers can vanish at any point, even while connecting. None of that may stop the service.
            try
            {
                await pipe.WaitForConnectionAsync(stopping);
                await SendReadings(pipe, stopping);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                stopping.ThrowIfCancellationRequested();
                log.LogDebug("Reader disconnected: {Reason}", e.Message);
            }

            try { pipe.Disconnect(); }
            catch (InvalidOperationException) { } // it never finished connecting
        }
    }

    private async Task SendReadings(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        Interlocked.Increment(ref _readers);
        try
        {
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(WriteTimeout); // drop a reader that stops reading
                await pipe.WriteAsync(Latest().ToBytes(), timeout.Token);
                await Task.Delay(Interval, stopping);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _readers);
        }
    }

    // Never pass off an old reading as current.
    private CpuReading Latest()
    {
        lock (_gate)
            return _latestTime != 0 && Stopwatch.GetElapsedTime(_latestTime) < MaxAge ? _latest : new(double.NaN, double.NaN);
    }

    private static NamedPipeServerStream CreatePipe(PipeOptions extra)
    {
        var access = new PipeSecurity();
        void Add(IdentityReference who, PipeAccessRights rights, AccessControlType type) => access.AddAccessRule(new(who, rights, type));

        Add(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny);
        using var self = WindowsIdentity.GetCurrent();
        Add(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow);
        // A write-restricted service can only write to what its own identity (S-1-5-80-hash) is allowed to; S-1-5-80-0 is all services.
        foreach (var id in self.Groups!.Where(g => g.Value.StartsWith("S-1-5-80-") && g.Value != "S-1-5-80-0"))
            Add(id, PipeAccessRights.FullControl, AccessControlType.Allow);
        Add(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.Read, AccessControlType.Allow);

        return NamedPipeServerStreamAcl.Create(CpuReading.PipeName, PipeDirection.Out, MaxReaders, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | extra, 0, CpuReading.Size, access);
    }
}
