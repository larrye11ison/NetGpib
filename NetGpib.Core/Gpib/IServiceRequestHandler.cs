namespace NetGpib.Core.Gpib;

// An instrument that is producing readings on its own and saying so with SRQ (the "push"
// model), registered with GpibTransport for its address. The transport's dispatcher waits for
// SRQ without holding the bus, then serial polls each registered instrument and hands it the
// status byte, so the bus is only busy while a finished reading is actually being transferred.
//
// Every method except Flush runs with exclusive use of the bus, on the dispatcher's thread or
// on the thread of another component's exchange. They should do the minimum bus traffic and
// must not block on anything else.
public interface IServiceRequestHandler
{
    // The instrument's status byte from a serial poll made after SRQ was seen (it may not be
    // this instrument that asked). Reads whatever is ready.
    void OnStatus(GpibSession session, byte status);

    // Called on every dispatcher pass, SRQ or not (several times a second): a watchdog for an
    // instrument that has gone quiet, e.g. because something reset it.
    void OnTick(GpibSession session);

    // Another component is about to exchange with this instrument, and has just finished. Lets
    // an instrument that can't take commands while a reading is pending (the Fluke 45 drops a
    // pending query and flags an error) stand aside and pick up again afterwards.
    void BeforeExchange(GpibSession session);
    void AfterExchange(GpibSession session);

    // A bus error while doing any of the above.
    void OnFault(Exception error);

    // The instrument isn't answering (switched off or unplugged): the dispatcher doesn't serial
    // poll it after SRQ, which would only time out, but still calls OnTick so the handler can
    // check now and then whether it's back.
    bool IsSuspended { get; }

    // Called without the bus, after any of the above: hand readings to their subscribers here,
    // so slow subscribers never hold up the bus.
    void Flush();
}
