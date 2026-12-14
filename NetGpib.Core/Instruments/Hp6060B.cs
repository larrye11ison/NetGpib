using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// HP (Agilent) 6060B and 6063B DC electronic loads: one driver for both, since they take the
// same commands and differ only in their ratings (see LoadLimits). Which one it is comes from
// *IDN?, asked once, the first time anything needs the limits. Programmed in HPSL, which is SCPI
// in all but name. From the 6060B/6063B Operating Manual (chapter 5) and checked on the user's
// 6060B (firmware A.03.01):
//   - *IDN? -> "HEWLETT-PACKARD,6060B,0,A.03.01" (no serial number);
//   - MODE:CURR, MODE:RES or MODE:VOLT (with the colon: "MODE VOLT" is -113 Undefined header)
//     selects constant current, resistance or voltage; MODE? answers CURR, RES or VOLT. Each
//     mode's level (CURR, RES, VOLT) can be set whichever mode is active, and takes effect when
//     its mode is selected;
//   - two CC ranges and three CR ranges (CURR:RANG / RES:RANG <value> picks the range holding that
//     value; the queries answer its full scale). A level must fit the present range, and changing
//     range briefly stops the input conducting (~0.2 ms), so the range is only changed when the
//     level needs another one;
//   - INPUT ON|OFF and INPUT? switch the input (it goes straight to the new state, not slewed);
//   - MEAS:VOLT?, MEAS:CURR?, MEAS:POW? measure; 9.9E+37 means overload;
//   - STAT:QUES:COND? is the protection/fault condition (0 when all's well); INP:PROT:CLE resets
//     latched protection;
//   - IEEE 488.2 status: *ESE/*SRE/*OPC? and MAV (bit 4) work, so the standard SCPI error checking
//     and SRQ-on-MAV streaming apply. A device clear only flushes I/O (mode, levels and input state
//     are kept).
public sealed class Hp6060B : ScpiInstrumentDriver, IStreamingInstrument
{
    public Hp6060B(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // Readings at or above this are the IEEE 488.2 "overload" value (9.9E+37).
    private const double Overload = 9e37;

    public static bool MatchesIdn(string idn) => LoadLimits.FromIdn(idn) is not null;

    private LoadLimits? _limits;

    // This load's ratings, once known (GetLimitsAsync).
    public LoadLimits? Limits => _limits;

    // This load's ratings: asks *IDN? the first time.
    public async Task<LoadLimits> GetLimitsAsync() =>
        _limits ??= LoadLimits.FromIdn(await IdentifyAsync())
            ?? throw new InvalidOperationException("This isn't a 6060B or 6063B.");

    public async Task<LoadMode> GetModeAsync() => (await QueryAsync("MODE?")).Trim().ToUpperInvariant() switch
    {
        var m when m.StartsWith("RES", StringComparison.Ordinal) => LoadMode.Resistance,
        var m when m.StartsWith("VOLT", StringComparison.Ordinal) => LoadMode.Voltage,
        _ => LoadMode.Current,
    };

    public Task SetModeAsync(LoadMode mode) => SendCommandAsync(mode switch
    {
        LoadMode.Resistance => "MODE:RES",
        LoadMode.Voltage => "MODE:VOLT",
        _ => "MODE:CURR",
    });

    public Task<bool> GetInputEnabledAsync() => QueryBoolAsync("INPUT?");

    public Task SetInputEnabledAsync(bool on) => SendCommandAsync(on ? "INPUT ON" : "INPUT OFF");

    public Task<double> GetCurrentSetpointAsync() => QueryDoubleAsync("CURR?");

    public Task<double> GetResistanceSetpointAsync() => QueryDoubleAsync("RES?");

    public Task<double> GetVoltageSetpointAsync() => QueryDoubleAsync("VOLT?");

    // The CC level, in the low range if it fits there.
    public async Task SetCurrentAsync(double amps)
    {
        var limits = await GetLimitsAsync();
        if (amps < 0 || amps > limits.MaxAmps)
            throw new ArgumentOutOfRangeException(nameof(amps), $"The {limits.Model}'s current is 0-{limits.MaxAmps} A.");
        var range = amps <= limits.LowCurrentRange ? limits.LowCurrentRange : limits.MaxAmps;
        if (await QueryDoubleAsync("CURR:RANG?") != range)
            await SendCommandAsync($"CURR:RANG {FormatNumber(range)}");
        await SendCommandAsync($"CURR {FormatNumber(amps)}");
    }

    // The present CC range's full scale (6 or 60 A on the 6060B, 1 or 10 A on the 6063B).
    public Task<double> GetCurrentRangeAsync() => QueryDoubleAsync("CURR:RANG?");

    // The CC level alone, in the present range, sent without checking for errors: for the
    // constant-power regulator, which sends one every few readings and keeps within the range
    // itself. (A checked command costs two more bus exchanges each time.)
    public Task SetCurrentLevelAsync(double amps) =>
        ExchangeAsync($"CURR {FormatNumber(amps)}", s =>
        {
            s.Write($"CURR {FormatNumber(amps)}");
            return true;
        });

    // The CR level, in the lowest range it fits in.
    public async Task SetResistanceAsync(double ohms)
    {
        var limits = await GetLimitsAsync();
        if (ohms < limits.MinOhms || ohms > limits.MaxOhms)
            throw new ArgumentOutOfRangeException(nameof(ohms), $"The {limits.Model}'s resistance is {limits.MinOhms}-{limits.MaxOhms} ohms.");
        var range = limits.ResistanceRanges.First(r => ohms <= r.Max).Max;
        if (await QueryDoubleAsync("RES:RANG?") != range)
            await SendCommandAsync($"RES:RANG {FormatNumber(range)}");
        await SendCommandAsync($"RES {FormatNumber(ohms)}");
    }

    public async Task SetVoltageAsync(double volts)
    {
        var limits = await GetLimitsAsync();
        if (volts < 0 || volts > limits.MaxVolts)
            throw new ArgumentOutOfRangeException(nameof(volts), $"The {limits.Model}'s voltage is 0-{limits.MaxVolts} V.");
        await SendCommandAsync($"VOLT {FormatNumber(volts)}");
    }

    public Task SetLevelAsync(LoadMode mode, double value) => mode switch
    {
        LoadMode.Resistance => SetResistanceAsync(value),
        LoadMode.Voltage => SetVoltageAsync(value),
        _ => SetCurrentAsync(value),
    };

    // Measurements; null on overload.
    public async Task<double?> MeasureVoltageAsync() => Measured(await QueryDoubleAsync("MEAS:VOLT?"));

    public async Task<double?> MeasureCurrentAsync() => Measured(await QueryDoubleAsync("MEAS:CURR?"));

    public async Task<double?> MeasurePowerAsync() => Measured(await QueryDoubleAsync("MEAS:POW?"));

    public async Task<int> GetStatusAsync() => (int)await QueryDoubleAsync("STAT:QUES:COND?");

    // Resets latched protection (the cause has to be gone, or it trips again).
    public Task ClearProtectionAsync() => SendCommandAsync("INP:PROT:CLE");

    public static double? Measured(double value) => Math.Abs(value) >= Overload ? null : value;

    // Voltage, current and the fault condition, one query at a time, each answered via SRQ on
    // MAV. Measurement only: nothing about the input changes.
    public StreamProtocol CreateStreamProtocol() =>
        new DeferredQueryProtocol(Address, ["MEAS:VOLT?", "MEAS:CURR?", "STAT:QUES:COND?"], ParseReadback);

    public static InstrumentReading ParseReadback(int address, string raw)
    {
        var parts = raw.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
            throw new IOException($"Expected voltage;current;status from the load, got '{raw}'");
        return new InstrumentReading(address, DateTimeOffset.Now,
        [
            new ReadingValue("voltage", Measured(ParseDouble(parts[0])), parts[0]),
            new ReadingValue("current", Measured(ParseDouble(parts[1])), parts[1]),
            new ReadingValue("status", ParseDouble(parts[2]), parts[2]),
        ]);
    }
}

// An HP 606xB load's ratings (Operating Manual, table 1-1).
public sealed record LoadLimits(
    string Model,
    double MaxAmps,
    double LowCurrentRange,
    double MaxVolts,
    double MaxWatts,
    // CR ranges, lowest first, by their lowest and highest values.
    IReadOnlyList<(double Min, double Max)> ResistanceRanges)
{
    public double MinOhms => ResistanceRanges[0].Min;
    public double MaxOhms => ResistanceRanges[^1].Max;

    // 60 V, 60 A, 300 W.
    public static readonly LoadLimits Hp6060B = new("6060B", 60, 6, 60, 300, [(0.033, 1), (1, 1000), (10, 10000)]);

    // 240 V, 10 A, 250 W.
    public static readonly LoadLimits Hp6063B = new("6063B", 10, 1, 240, 250, [(0.2, 24), (24, 10000), (240, 50000)]);

    public static readonly IReadOnlyList<LoadLimits> All = [Hp6060B, Hp6063B];

    // The widest of each, for what's set before the model is known (a programme's parameters):
    // the driver then holds a value to its own model's limits.
    public static readonly LoadLimits Widest = new("6060B/6063B",
        All.Max(l => l.MaxAmps), All.Max(l => l.LowCurrentRange), All.Max(l => l.MaxVolts), All.Max(l => l.MaxWatts),
        [(All.Min(l => l.MinOhms), All.Max(l => l.MaxOhms))]);

    // "HEWLETT-PACKARD,6063B,0,A.03.01" -> the 6063B's.
    public static LoadLimits? FromIdn(string idn)
    {
        var compact = idn.Replace(" ", "");
        return All.FirstOrDefault(l => compact.Contains($",{l.Model},", StringComparison.OrdinalIgnoreCase));
    }
}

// What an electronic load holds constant.
public enum LoadMode
{
    Current,
    Resistance,
    Voltage,
}
