using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Streaming;

// Streaming for IEEE 488.2 instruments that only measure in answer to a query: send the query,
// let go of the bus, and read the answer when the instrument raises SRQ on MAV (message
// available) - instead of holding the bus while it measures. Continuous mode sends the next
// query as soon as an answer has been read.
//
// While a query is outstanding the instrument can't take other commands (the Fluke 45 drops
// both and flags a query error), so another component's exchange first cancels it with a
// device clear (only flushes I/O on these instruments) and the query is sent again afterwards.
public sealed class DeferredQueryProtocol : StreamProtocol
{
    private const byte StatusMav = 1 << 4;

    private readonly string _query;
    private readonly Func<int, string, InstrumentReading> _parse;
    private bool _outstanding;
    private bool _resume;

    public DeferredQueryProtocol(int address, string query, Func<int, string, InstrumentReading> parse,
        TimeSpan? patience = null) : base(address)
    {
        _query = query;
        _parse = parse;
        Patience = patience ?? TimeSpan.FromSeconds(10);
    }

    public override TimeSpan Patience { get; }

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        Cancel(session);
        session.Write("*SRE 16");
        if (mode == StreamMode.Continuous)
            Send(session);
    }

    protected override void Restore(GpibSession session)
    {
        Cancel(session);
        session.Write("*SRE 0");
    }

    public override void Trigger(GpibSession session)
    {
        if (!_outstanding)
            Send(session);
    }

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if (!_outstanding || (status & StatusMav) == 0)
            return null;
        _outstanding = false;
        var reading = _parse(Address, session.Read());
        if (Mode == StreamMode.Continuous)
            Send(session);
        return reading;
    }

    public override void BeforeExchange(GpibSession session)
    {
        _resume = _outstanding;
        Cancel(session);
    }

    public override void AfterExchange(GpibSession session)
    {
        // A device clear by the exchange itself also drops an outstanding query - which was
        // already cancelled above, so there's nothing extra to put back.
        if (_resume && Mode != StreamMode.Off)
            Send(session);
        _resume = false;
    }

    public override void Rearm(GpibSession session)
    {
        var wanted = _outstanding || Mode == StreamMode.Continuous;
        Apply(session, Mode);
        if (wanted && !_outstanding)
            Send(session);
    }

    private void Send(GpibSession session)
    {
        session.Write(_query);
        _outstanding = true;
    }

    private void Cancel(GpibSession session)
    {
        if (!_outstanding)
            return;
        _outstanding = false;
        session.Clear();
    }
}
