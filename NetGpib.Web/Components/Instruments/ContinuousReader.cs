namespace NetGpib.Web.Components.Instruments;

// One back-to-back read loop per instrument card: each iteration runs as soon as the previous
// one finishes, no timer. Pacing comes from the instrument/bus itself. Iterations report their
// own errors (and back off briefly on failure so a dead instrument doesn't spin the CPU).
public sealed class ContinuousReader
{
    private CancellationTokenSource? _cts;

    public bool IsRunning => _cts is not null;

    public void Start(Func<CancellationToken, Task> iteration)
    {
        if (_cts is not null)
            return;

        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await iteration(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, CancellationToken.None);
                }
            }
        }, token);
    }

    // Cancel only - deliberately not disposing the CTS, since the loop may still be checking
    // the token on its way out.
    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
    }
}
