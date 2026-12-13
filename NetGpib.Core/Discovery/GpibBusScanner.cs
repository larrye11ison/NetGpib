using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments;

namespace NetGpib.Core.Discovery;

public sealed class GpibBusScanner
{
    private readonly GpibTransport _transport;
    private readonly InstrumentAssignmentStore _assignments;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DiscoveredInstrument> _known = new();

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
            catch (GpibException ex) when (!ex.IsAdapterFailure)
            {
                continue;
            }

            if (!hasListener)
                continue;

            results.Add(await ClassifyAsync(pad).ConfigureAwait(false));
        }

        foreach (var gone in _known.Keys.Except(results.Select(r => r.Address)))
            _known.TryRemove(gone, out _);

        return results;
    }

    // Public so a per-instrument detail page can look up/refresh a single address without
    // re-scanning the whole bus.
    // What the last scan (and any classification since) found, by address. Lets pages that
    // only need to *pick* an instrument, like the programme editor, avoid touching the bus.
    public IReadOnlyList<DiscoveredInstrument> KnownInstruments =>
        _known.Values.OrderBy(i => i.Address).ToList();

    public async Task<DiscoveredInstrument> ClassifyAsync(int pad)
    {
        var result = await ClassifyCoreAsync(pad).ConfigureAwait(false);
        _known[pad] = result;
        return result;
    }

    private async Task<DiscoveredInstrument> ClassifyCoreAsync(int pad)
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

        // Assigned to an instrument with its own identity query (the 522's "ID?"): ask that, and
        // never *IDN?, which it takes as a bad setting.
        if (savedDefinition is { SupportsIdn: true, UsesStandardIdn: false })
        {
            var own = await TryIdentifyAsync(pad, savedDefinition).ConfigureAwait(false);
            return new DiscoveredInstrument
            {
                Address = pad,
                Status = own is not null ? InstrumentStatus.Identified : InstrumentStatus.Assumed,
                DefinitionKey = savedKey,
                DisplayName = savedDefinition.DisplayName,
                RawIdn = own,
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
            // assumed/unassigned path below. A slow instrument may have started answering just
            // as the short timeout expired, and the rest of that reply would otherwise be read
            // as the answer to the next query (this is how the 66332A ended up identified as
            // "EWLETT-PACKARD,..."), so read whatever is left and throw it away. Not a device
            // clear: on older instruments, and on the Sorensen DLM, that resets them to their
            // power-on state - a high price for an instrument that simply doesn't know *IDN?.
            // (Addresses already assigned to a non-IDN instrument never get *IDN? at all - see
            // above - so this is only for unassigned addresses and *IDN? instruments that
            // didn't answer.)
            try
            {
                await _transport.ReadAsync(pad, GpibTimeout.T300ms).ConfigureAwait(false);
            }
            catch (GpibException)
            {
            }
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

        // Not a *IDN? instrument we know: try the ones with an identity query of their own.
        // Only for addresses not already assigned to something (a saved non-IDN meter, like
        // the Keithley 199, can be thrown by commands it doesn't know).
        if (savedKey is null)
        {
            foreach (var def in InstrumentRegistry.Definitions.Where(d => d.SupportsIdn && !d.UsesStandardIdn))
            {
                if (await TryIdentifyAsync(pad, def).ConfigureAwait(false) is not { } own)
                    continue;
                await _assignments.SetAssignmentAsync(pad, def.Key).ConfigureAwait(false);
                return new DiscoveredInstrument
                {
                    Address = pad,
                    Status = InstrumentStatus.Identified,
                    DefinitionKey = def.Key,
                    DisplayName = def.DisplayName,
                    RawIdn = own,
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

    // Asks with the definition's own identity query; its answer if it matches, else null.
    private async Task<string?> TryIdentifyAsync(int pad, InstrumentDefinition def)
    {
        try
        {
            // Asked twice if need be: the 522 sometimes doesn't answer the first query after a
            // string it rejected (such as the "*IDN?" just sent).
            string answer;
            try
            {
                answer = await _transport.QueryAsync(pad, def.IdQuery, GpibTimeout.T1s).ConfigureAwait(false);
            }
            catch (GpibException ex) when (!ex.IsAdapterFailure)
            {
                answer = await _transport.QueryAsync(pad, def.IdQuery, GpibTimeout.T1s).ConfigureAwait(false);
            }
            if (def.IdnMatch?.Invoke(answer) != true)
                return null;
            return answer.Trim();
        }
        catch (GpibException)
        {
            return null;
        }
    }

    public Task AssignAsync(int pad, string definitionKey) =>
        _assignments.SetAssignmentAsync(pad, definitionKey);
}
