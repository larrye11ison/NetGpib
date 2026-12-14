using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// Constant power for the HP 6060B and 6063B, which have no CP mode of its own: the load runs in CC, and on
// every reading the current is set to target / measured voltage. It's done here, on the server,
// rather than in a page, so it carries on with the browser closed and two tabs can't both be
// steering the same load. One regulator per load (address); it keeps the load's readings
// running (a stream lease) while it's on.
//
// How close it gets depends on how fast readings come (about 3-6 a second over GPIB) and on the
// source: against a stiff source (a power supply, a battery) the first correction is all but
// exact; one whose voltage sags with current takes a few readings to settle. Between readings
// the load holds a constant current, so the power follows the voltage until the next correction.
//
// Safety: the current is never set above MaxAmps, and the target can't be above the load's rated
// power (300 W on the 6060B, 250 W on the 6063B). The current rises by at most half again (plus
// 0.1 A) per reading, so a reading taken before a source was connected (near 0 V, which would
// ask for a huge current) can't slam it; below MinVolts the current is set to 0 rather than P/V.
public sealed class ConstantPowerRegulators(InstrumentStreams streams)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, ConstantPowerRegulator> _regulators = new();

    // The regulator for this load, if constant power is on for it.
    public ConstantPowerRegulator? For(int address)
    {
        lock (_gate)
            return _regulators.GetValueOrDefault(address);
    }

    // Switches the load to CC and starts holding it at this power (or changes the target if
    // it's already on).
    public async Task<ConstantPowerRegulator> StartAsync(Hp6060B load, double watts, double maxAmps)
    {
        ConstantPowerRegulator? regulator;
        lock (_gate)
            regulator = _regulators.GetValueOrDefault(load.Address);
        if (regulator is not null)
        {
            regulator.SetTarget(watts, maxAmps);
            return regulator;
        }

        var limits = await load.GetLimitsAsync();
        var stream = streams.For(load) ?? throw new InvalidOperationException("The load's readings are being streamed as another instrument type.");
        regulator = new ConstantPowerRegulator(load, limits, stream, watts, maxAmps);
        await regulator.BeginAsync();
        lock (_gate)
        {
            if (_regulators.TryGetValue(load.Address, out var raced))
            {
                regulator.Dispose();
                raced.SetTarget(watts, maxAmps);
                return raced;
            }
            _regulators[load.Address] = regulator;
        }
        Changed?.Invoke(load.Address);
        return regulator;
    }

    // Stops steering the load. It stays in CC at the last current set.
    public void Stop(int address)
    {
        ConstantPowerRegulator? regulator;
        lock (_gate)
        {
            if (!_regulators.Remove(address, out regulator))
                return;
        }
        regulator.Dispose();
        Changed?.Invoke(address);
    }

    // Constant power was switched on or off for this address.
    public event Action<int>? Changed;
}

public sealed class ConstantPowerRegulator : IDisposable
{
    public const double MinVolts = 0.5;

    // Smaller changes than this aren't sent: each costs a bus exchange that interrupts the
    // measurement in progress.
    private const double DeadbandFraction = 0.002;
    private const double DeadbandAmps = 0.002;

    private readonly Hp6060B _load;
    private readonly LoadLimits _limits;
    private readonly InstrumentStream _stream;
    private InstrumentStream.Lease? _lease;
    private readonly object _gate = new();
    private double _range;
    private int _adjusting;
    private bool _disposed;

    internal ConstantPowerRegulator(Hp6060B load, LoadLimits limits, InstrumentStream stream, double watts, double maxAmps)
    {
        _load = load;
        _limits = limits;
        _stream = stream;
        SetTarget(watts, maxAmps);
    }

    public int Address => _load.Address;

    public double TargetWatts { get; private set; }

    // The highest current it may set (at most the load's rating: 60 A on the 6060B, 10 A on the 6063B).
    public double MaxAmps { get; private set; }

    // The last current set, and the power measured at the last reading.
    public double? LastAmps { get; private set; }
    public double? LastWatts { get; private set; }

    // Why it couldn't set the current last time, or null.
    public string? Error { get; private set; }

    public void SetTarget(double watts, double maxAmps)
    {
        if (watts < 0 || watts > _limits.MaxWatts)
            throw new ArgumentOutOfRangeException(nameof(watts), $"The {_limits.Model}'s power is 0-{_limits.MaxWatts} W.");
        lock (_gate)
        {
            TargetWatts = watts;
            MaxAmps = Math.Clamp(maxAmps, 0, _limits.MaxAmps);
        }
    }

    internal async Task BeginAsync()
    {
        // From the present current (whatever CC level it has), in CC.
        LastAmps = await _load.GetCurrentSetpointAsync();
        _range = await _load.GetCurrentRangeAsync();
        await _load.SetModeAsync(LoadMode.Current);
        _stream.Reading += OnReading;
        _lease = _stream.Run();
    }

    private void OnReading(InstrumentReading reading)
    {
        if (reading.Find("voltage")?.Value is not { } volts || reading.Find("current")?.Value is not { } amps)
            return;
        LastWatts = volts * amps;
        // Readings come on the stream's dispatcher; the correction is a bus exchange of its own,
        // so it runs separately, one at a time (readings meanwhile are skipped).
        if (Interlocked.CompareExchange(ref _adjusting, 1, 0) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await AdjustAsync(volts);
            }
            finally
            {
                Interlocked.Exchange(ref _adjusting, 0);
            }
        });
    }

    private async Task AdjustAsync(double volts)
    {
        double target, maxAmps;
        lock (_gate)
        {
            if (_disposed)
                return;
            (target, maxAmps) = (TargetWatts, MaxAmps);
        }
        var previous = LastAmps ?? 0;
        var wanted = volts < MinVolts ? 0 : target / volts;
        wanted = Math.Min(wanted, maxAmps);
        wanted = Math.Min(wanted, previous * 1.5 + 0.1);
        wanted = Math.Max(0, Math.Round(wanted, 4));
        if (Math.Abs(wanted - previous) < Math.Max(DeadbandAmps, previous * DeadbandFraction))
            return;
        try
        {
            if (wanted > _range)
            {
                // Out of the low range: the full set (switches range, which briefly stops the
                // input conducting). It doesn't go back down while regulating.
                await _load.SetCurrentAsync(wanted);
                _range = _limits.MaxAmps;
            }
            else
            {
                await _load.SetCurrentLevelAsync(wanted);
            }
            LastAmps = wanted;
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _stream.Reading -= OnReading;
        _lease?.Dispose();
        _lease = null;
    }
}
