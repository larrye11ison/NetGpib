using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments;

namespace NetGpib.Core.Discovery;

public sealed class GpibBusScanner
{
    private readonly GpibTransport _transport;
    private readonly InstrumentBook _book;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DiscoveredInstrument> _known = new();

    public GpibBusScanner(GpibTransport transport, InstrumentBook book)
    {
        _transport = transport;
        _book = book;
        // An adapter that goes offline or is unplugged (or a bus removed): whatever was confirmed
        // on it is no longer known to be there.
        _transport.BusStatusChanged += ForgetConfirmationsOnLostBuses;
        ForgetConfirmationsOnLostBuses();
    }

    public InstrumentBook Book => _book;

    private void ForgetConfirmationsOnLostBuses()
    {
        var buses = _transport.Buses.ToDictionary(b => b.Id);
        foreach (var bus in _book.All.Select(r => r.Confirmed?.Bus).OfType<int>().Distinct().ToList())
        {
            if (!buses.TryGetValue(bus, out var b) || b.Problem is not null)
                _book.ClearConfirmationsOnBus(bus);
        }
    }

    // Every bus, side by side (each has its own lock, so they're scanned at the same time). A
    // bus whose adapter isn't working is left out and its problem recorded in BusProblems; the
    // rest are still scanned. Throws only if no bus could be scanned at all.
    public async Task<IReadOnlyList<DiscoveredInstrument>> ScanAsync()
    {
        var scans = _transport.Buses.Select(async bus =>
        {
            try
            {
                return (bus, results: await ScanBusAsync(bus).ConfigureAwait(false), error: (Exception?)null);
            }
            catch (Exception ex) when (ex is GpibException or GpibBusUnavailableException or DllNotFoundException or ObjectDisposedException)
            {
                return (bus, results: (IReadOnlyList<DiscoveredInstrument>)[], error: ex);
            }
        }).ToList();
        var outcomes = await Task.WhenAll(scans).ConfigureAwait(false);

        var scanned = outcomes.Where(o => o.error is null).ToList();
        if (scanned.Count == 0 && outcomes.FirstOrDefault(o => o.error is not null).error is { } first)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);

        BusProblems = outcomes.Where(o => o.error is not null)
            .ToDictionary(o => o.bus.Id, o => o.error!.Message);

        var results = outcomes.SelectMany(o => o.results).OrderBy(r => r.Address).ToList();
        // Forget what's gone - on the buses that were scanned; an offline bus's instruments
        // stay known (they're probably still there).
        var scannedBuses = scanned.Select(o => o.bus.Id).ToHashSet();
        foreach (var gone in _known.Keys.Where(a => scannedBuses.Contains(GpibAddress.BusOf(a))).Except(results.Select(r => r.Address)))
            _known.TryRemove(gone, out _);

        return results;
    }

    // Buses that couldn't be scanned last time, by bus id: why.
    public IReadOnlyDictionary<int, string> BusProblems { get; private set; } = new Dictionary<int, string>();

    // One bus only (the others aren't touched). Throws if it can't be scanned.
    public async Task<IReadOnlyList<DiscoveredInstrument>> ScanBusAsync(int busId)
    {
        var bus = _transport.FindBus(busId) ?? throw new InvalidOperationException($"There's no bus {busId}.");
        var problems = new Dictionary<int, string>(BusProblems);
        try
        {
            var results = await ScanBusAsync(bus).ConfigureAwait(false);
            foreach (var gone in _known.Keys.Where(a => GpibAddress.BusOf(a) == busId).Except(results.Select(r => r.Address)))
                _known.TryRemove(gone, out _);
            problems.Remove(busId);
            return results;
        }
        catch (Exception ex)
        {
            problems[busId] = ex.Message;
            throw;
        }
        finally
        {
            BusProblems = problems;
        }
    }

    private async Task<IReadOnlyList<DiscoveredInstrument>> ScanBusAsync(GpibBus bus)
    {
        var pads = Enumerable.Range(GpibAddress.MinPad, GpibAddress.MaxPad - GpibAddress.MinPad + 1).ToList();
        var listeners = await bus.FindListenersAsync(pads).ConfigureAwait(false);
        // Confirmations of instruments that are no longer here are over.
        _book.ClearConfirmationsOnBus(bus.Id, listeners);
        var results = new List<DiscoveredInstrument>();
        foreach (var pad in listeners.Order())
            results.Add(await ClassifyAsync(GpibAddress.Of(bus.Id, pad)).ConfigureAwait(false));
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
        var result = Resolve(await ClassifyCoreAsync(pad).ConfigureAwait(false));
        _known[pad] = result;
        return result;
    }

    // What's known about the address from the last classification, matched again against the
    // named instruments (after one is named, confirmed or re-pointed), without touching the bus.
    public DiscoveredInstrument? Refresh(int address)
    {
        if (!_known.TryGetValue(address, out var known))
            return null;
        var result = Resolve(known);
        _known[address] = result;
        return result;
    }

    public DiscoveredInstrument? Known(int address) => _known.GetValueOrDefault(address);

    // The model expected at this address from the named instruments: the one confirmed here, or
    // else (for safety) one that mustn't be sent *IDN?, or else one with its own ID query, or
    // else any.
    private InstrumentDefinition? ExpectedModel(int address)
    {
        var bus = GpibAddress.BusOf(address);
        var pad = GpibAddress.PadOf(address);
        var records = _book.AtPad(pad);
        var confirmedHere = records.FirstOrDefault(r => r.Confirmed is { } p && p.Bus == bus && p.Pad == pad);
        var definitions = records.Select(r => r.Definition).OfType<InstrumentDefinition>().ToList();
        return confirmedHere?.Definition
            ?? definitions.FirstOrDefault(d => !d.SupportsIdn)
            ?? definitions.FirstOrDefault(d => !d.UsesStandardIdn)
            ?? definitions.FirstOrDefault();
    }

    // Which named instrument it is. An instrument that reports a serial number is recognised
    // by it, wherever it is (and named after it the first time). Otherwise it's matched by model
    // and the GPIB address it's expected at, on any adapter, leaving out ones confirmed to be
    // somewhere else: settled only once the user confirms it.
    private DiscoveredInstrument Resolve(DiscoveredInstrument found)
    {
        found = found with { Match = InstrumentMatch.Unnamed, InstrumentId = null, Nickname = null, Candidates = [] };
        if (found.DefinitionKey is not { } key)
            return found;
        var bus = GpibAddress.BusOf(found.Address);
        var pad = GpibAddress.PadOf(found.Address);

        // Something verified as another model answers here: nothing else is confirmed here.
        if (found.Status == InstrumentStatus.Identified)
            _book.ClearPlaceUnlessModel(bus, pad, key);

        if (found.Serial is { } serial)
        {
            var record = _book.BySerial(key, serial)
                // An instrument named before its serial number was known (e.g. from the old
                // address -> model assignments) and expected here.
                ?? (_book.OfModel(key).Where(r => r.Pad == pad && r.Serial is null && !ConfirmedElsewhere(r, bus, pad)).ToList() is [var only] ? only : null)
                ?? _book.Create(_book.FreeNickname($"{InstrumentRegistry.FindByKey(key)?.Model ?? key} {serial}"), key, pad, serial);
            if (record.Confirmed is not { } p || p.Bus != bus || p.Pad != pad || record.Serial != serial)
                _book.Confirm(record.Id, bus, pad, serial);
            return found with { Match = InstrumentMatch.BySerial, InstrumentId = record.Id, Nickname = _book.Find(record.Id)?.Nickname ?? record.Nickname };
        }

        var candidates = _book.OfModel(key).Where(r => r.Pad == pad && !ConfirmedElsewhere(r, bus, pad)).ToList();
        if (candidates.FirstOrDefault(r => r.Confirmed is not null) is { } confirmed)
            return found with { Match = InstrumentMatch.Confirmed, InstrumentId = confirmed.Id, Nickname = confirmed.Nickname };
        return candidates switch
        {
            [] => found,
            [var likely] => found with { Match = InstrumentMatch.Likely, InstrumentId = likely.Id, Nickname = likely.Nickname },
            _ => found with { Match = InstrumentMatch.Ambiguous, Candidates = candidates.Select(c => c.Id).ToList() },
        };
    }

    private static bool ConfirmedElsewhere(InstrumentRecord record, int bus, int pad) =>
        record.Confirmed is { } p && (p.Bus != bus || p.Pad != pad);

    // The user says the instrument at this address is this named one.
    public DiscoveredInstrument? Confirm(int address, Guid instrumentId)
    {
        var known = Known(address);
        _book.Confirm(instrumentId, GpibAddress.BusOf(address), GpibAddress.PadOf(address), known?.Serial);
        return Refresh(address);
    }

    // Names the instrument at this address (a new named instrument), confirmed to be here. With
    // a model for one that didn't identify itself.
    public async Task<DiscoveredInstrument> NameAsync(int address, string nickname, string? definitionKey = null)
    {
        var known = Known(address);
        var key = definitionKey ?? known?.DefinitionKey ?? throw new ArgumentException("Choose what model it is.");
        _book.Create(nickname, key, GpibAddress.PadOf(address), known?.DefinitionKey == key ? known.Serial : null,
            new InstrumentPlace(GpibAddress.BusOf(address), GpibAddress.PadOf(address), DateTimeOffset.Now));
        return known?.DefinitionKey == key ? Refresh(address)! : await ClassifyAsync(address).ConfigureAwait(false);
    }

    // The instrument here is really another model (one that can't say what it is).
    public async Task<DiscoveredInstrument> ChangeModelAsync(int address, string definitionKey)
    {
        var known = Known(address);
        var model = InstrumentRegistry.FindByKey(definitionKey)?.Model ?? definitionKey;
        if (known?.InstrumentId is { } id)
        {
            _book.ChangeModel(id, definitionKey);
            _book.Confirm(id, GpibAddress.BusOf(address), GpibAddress.PadOf(address));
        }
        else
        {
            _book.Create(_book.FreeNickname($"{model} @{GpibAddress.PadOf(address)}"), definitionKey, GpibAddress.PadOf(address), null,
                new InstrumentPlace(GpibAddress.BusOf(address), GpibAddress.PadOf(address), DateTimeOffset.Now));
        }
        return await ClassifyAsync(address).ConfigureAwait(false);
    }

    private async Task<DiscoveredInstrument> ClassifyCoreAsync(int pad)
    {
        var savedDefinition = ExpectedModel(pad);
        var savedKey = savedDefinition?.Key;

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
                return new DiscoveredInstrument
                {
                    Address = pad,
                    Status = InstrumentStatus.Identified,
                    DefinitionKey = match.Key,
                    DisplayName = match.DisplayNameFor(idn),
                    RawIdn = idn,
                    Serial = InstrumentBook.SerialFromIdn(idn),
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
                DisplayName = savedDefinition?.DisplayNameFor(idn) ?? savedKey,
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
}
