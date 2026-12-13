using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Streaming;

// Streaming for IEEE 488.2 instruments that only measure in answer to a query: send the query,
// let go of the bus, and read the answer when the instrument raises SRQ on MAV (message
// available) - instead of holding the bus while it measures. Continuous mode sends the next
// query as soon as an answer has been read.
//
// A reading can take several queries, sent one after another (each one's answer read before
// the next is sent); the answers are joined with ';' for the parser. A compound query such as
// "MEAS:VOLT?;:MEAS:CURR?" would not do: MAV is set as soon as the first answer is ready, and
// reading the rest then holds the bus while the instrument measures (~40 ms on the 66332A).
//
// While a query is outstanding the instrument can't take other commands (the Fluke 45 drops
// both and flags a query error), so another component's exchange first cancels it with a
// device clear (only flushes I/O on these instruments) and the reading is started again
// afterwards.
public class DeferredQueryProtocol : StreamProtocol
{
    private const byte StatusMav = 1 << 4;

    private readonly string[] _queries;
    private readonly Func<int, string, InstrumentReading> _parse;
    private readonly List<string> _answers = [];
    private bool _outstanding;
    private bool _resume;

    public DeferredQueryProtocol(int address, string query, Func<int, string, InstrumentReading> parse,
        TimeSpan? patience = null) : this(address, [query], parse, patience)
    {
    }

    public DeferredQueryProtocol(int address, IReadOnlyList<string> queries, Func<int, string, InstrumentReading> parse,
        TimeSpan? patience = null) : base(address)
    {
        if (queries.Count == 0)
            throw new ArgumentException("At least one query is needed.", nameof(queries));
        _queries = [.. queries];
        _parse = parse;
        Patience = patience ?? TimeSpan.FromSeconds(10);
    }

    public override TimeSpan Patience { get; }

    // Cancel an outstanding query by reading its answer and throwing it away, instead of with a
    // device clear - for instruments where a device clear does more than flush the I/O (on the
    // Sorensen DLM's M9 interface it resets the supply to its power-on state: 0 V, 0 A).
    // Costs one measurement's time per cancel.
    public bool CancelByReading { get; init; }

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        Cancel(session);
        session.Write("*SRE 16");
        Prepare(session);
        if (mode == StreamMode.Continuous)
            Begin(session);
    }

    protected override void Restore(GpibSession session)
    {
        Cancel(session);
        session.Write("*SRE 0");
        Unprepare(session);
    }

    // Instrument-specific setup before the first query (e.g. stop free-running so each query
    // takes a fresh reading), and its undoing.
    protected virtual void Prepare(GpibSession session)
    {
    }

    protected virtual void Unprepare(GpibSession session)
    {
    }

    public override void Trigger(GpibSession session)
    {
        if (!_outstanding)
            Begin(session);
    }

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if (!_outstanding || (status & StatusMav) == 0)
            return null;
        _answers.Add(session.Read().Trim());
        if (_answers.Count < _queries.Length)
        {
            session.Write(_queries[_answers.Count]);
            return null;
        }

        _outstanding = false;
        var raw = string.Join(";", _answers);
        _answers.Clear();
        if (Mode == StreamMode.Continuous)
            Begin(session);
        return _parse(Address, raw);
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
            Begin(session);
        _resume = false;
    }

    public override void Rearm(GpibSession session)
    {
        var wanted = _outstanding || Mode == StreamMode.Continuous;
        Apply(session, Mode);
        if (wanted && !_outstanding)
            Begin(session);
    }

    // Starts a reading from its first query (dropping any half-collected one).
    private void Begin(GpibSession session)
    {
        _answers.Clear();
        session.Write(_queries[0]);
        _outstanding = true;
    }

    private void Cancel(GpibSession session)
    {
        if (!_outstanding)
            return;
        _outstanding = false;
        _answers.Clear();
        if (!CancelByReading)
        {
            session.Clear();
            return;
        }

        try
        {
            session.Read();
        }
        catch (GpibException)
        {
            // No answer came (it was already read, or the instrument dropped the query): there's
            // nothing left to be mistaken for the next reply either way.
        }
    }
}
