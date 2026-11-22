using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments;

namespace NetGpib.Core.Discovery;

public sealed class GpibBusScanner
{
    private readonly GpibTransport _transport;
    private readonly InstrumentAssignmentStore _assignments;

    public GpibBusScanner(GpibTransport transport, InstrumentAssignmentStore assignments)
    {
        _transport = transport;
        _assignments = assignments;
    }

    public async Task<IReadOnlyList<DiscoveredInstrument>> ScanAsync()
    {
        var results = new List<DiscoveredInstrument>();

        for (var pad = 1; pad <= 30; pad++)
        {
            bool hasListener;
            try
            {
                hasListener = await _transport.CheckListenerAsync(pad).ConfigureAwait(false);
            }
            catch (GpibException)
            {
                continue;
            }

            if (!hasListener)
                continue;

            results.Add(await ClassifyAsync(pad).ConfigureAwait(false));
        }

        return results;
    }

    // Public so a per-instrument detail page can look up/refresh a single address without
    // re-scanning the whole bus.
    public async Task<DiscoveredInstrument> ClassifyAsync(int pad)
    {
        var savedKey = _assignments.GetAssignment(pad);
        var savedDefinition = savedKey is not null ? InstrumentRegistry.FindByKey(savedKey) : null;

        // Once an address is already trusted as a known non-IDN instrument, never probe it
        // with *IDN? again. Confirmed on the Keithley 199: unlike the 3478A, it doesn't
        // gracefully ignore unrecognized characters - sending "*IDN?" desyncs its command
        // parser (shows up garbled on the front-panel display) and needs a Device Clear to
        // recover. Re-probing on every scan was re-triggering this every time.
        if (savedDefinition is not null && !savedDefinition.SupportsIdn)
        {
            return new DiscoveredInstrument
            {
                Address = pad,
                Status = InstrumentStatus.Assumed,
                DefinitionKey = savedKey,
                DisplayName = savedDefinition.DisplayName,
                RawIdn = null,
            };
        }

        string? idn = null;
        try
        {
            // Short timeout: non-SCPI instruments (e.g. the HP 3478A) don't answer *IDN? at
            // all, and we don't want a 30-address scan stalling on every one of them.
            idn = await _transport.QueryAsync(pad, "*IDN?", GpibTimeout.T1s).ConfigureAwait(false);
        }
        catch (GpibException)
        {
            // No IDN support, or it didn't respond in time - fall through to the
            // assumed/unassigned path below.
        }

        if (!string.IsNullOrWhiteSpace(idn))
        {
            var match = InstrumentRegistry.MatchIdn(idn);
            if (match is not null)
            {
                // A live *IDN? match always wins and refreshes the stored assignment -
                // this is exactly the case where "Assumed" must NOT be shown next scan.
                await _assignments.SetAssignmentAsync(pad, match.Key).ConfigureAwait(false);
                return new DiscoveredInstrument
                {
                    Address = pad,
                    Status = InstrumentStatus.Identified,
                    DefinitionKey = match.Key,
                    DisplayName = match.DisplayName,
                    RawIdn = idn,
                };
            }
        }

        if (savedKey is not null)
        {
            return new DiscoveredInstrument
            {
                Address = pad,
                Status = InstrumentStatus.Assumed,
                DefinitionKey = savedKey,
                DisplayName = savedDefinition?.DisplayName ?? savedKey,
                RawIdn = idn,
            };
        }

        return new DiscoveredInstrument
        {
            Address = pad,
            Status = InstrumentStatus.Unassigned,
            RawIdn = idn,
        };
    }

    public Task AssignAsync(int pad, string definitionKey) =>
        _assignments.SetAssignmentAsync(pad, definitionKey);
}
