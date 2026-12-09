using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Streaming;

public enum StreamMode
{
    // Not streaming: the instrument is left in its normal (pull) mode.
    Off,

    // Measuring on its own as fast as it's set up to, raising SRQ for each reading (bench).
    Continuous,

    // Idle until triggered, then raising SRQ when that one reading is ready (programmes).
    Triggered,
}

// A driver that can push its readings.
public interface IStreamingInstrument : IInstrumentDriver
{
    StreamProtocol CreateStreamProtocol();
}

// How one instrument model streams: which SRQ condition means "reading ready", how to put it in
// continuous or triggered mode, and how to read and parse a reading. One instance per stream,
// so it can keep state (e.g. whether a query is outstanding). Every method runs with exclusive
// use of the bus; InstrumentStream decides when each is called.
public abstract class StreamProtocol
{
    protected StreamProtocol(int address)
    {
        Address = address;
    }

    public int Address { get; }

    public StreamMode Mode { get; private set; } = StreamMode.Off;

    // How long without a reading (while one is expected) before the stream assumes the
    // instrument lost its setup and calls Rearm.
    public virtual TimeSpan Patience => TimeSpan.FromSeconds(10);

    public void Start(GpibSession session, StreamMode mode)
    {
        if (mode == StreamMode.Off)
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (Mode == StreamMode.Off)
            OnFirstStart(session);
        Mode = mode;
        Apply(session, mode);
    }

    public void Stop(GpibSession session)
    {
        if (Mode == StreamMode.Off)
            return;
        Mode = StreamMode.Off;
        Restore(session);
    }

    // The instrument has gone (switched off or unplugged): stop without talking to it. It comes
    // back in its power-on setup anyway.
    public void Abandon() => Mode = StreamMode.Off;

    // Once, before the instrument is first switched to streaming: e.g. note its trigger mode
    // so Restore can put it back.
    protected virtual void OnFirstStart(GpibSession session)
    {
    }

    // Set up SRQ and the trigger mode; in continuous mode, get readings coming.
    protected abstract void Apply(GpibSession session, StreamMode mode);

    // Back to normal (pull) operation: SRQ off, the trigger mode it had.
    protected abstract void Restore(GpibSession session);

    // Triggered mode: take one reading now.
    public abstract void Trigger(GpibSession session);

    // A serial poll returned this status byte; read and return the reading if one is ready.
    public abstract InstrumentReading? Service(GpibSession session, byte status);

    // Another component's exchange with the instrument (see IServiceRequestHandler).
    public virtual void BeforeExchange(GpibSession session)
    {
    }

    public virtual void AfterExchange(GpibSession session)
    {
        // Older meters go back to their power-on setup on a device clear.
        if (session.ClearIssued)
            Rearm(session);
    }

    // The instrument has gone quiet (or was reset): set it up again from scratch.
    public virtual void Rearm(GpibSession session) => Apply(session, Mode);

    // Every dispatcher pass while streaming (several times a second), for a protocol that
    // waits before asking again (the 2420 re-checks its output once a second while it's off).
    public virtual void Tick(GpibSession session)
    {
    }
}
