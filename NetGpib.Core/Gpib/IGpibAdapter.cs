namespace NetGpib.Core.Gpib;

// One GPIB adapter: the controller of one bus. GpibBus does the locking, the SRQ dispatching
// and the bookkeeping; an adapter only moves bytes. Every method is a blocking call made with
// exclusive use of the bus (GpibBus's lock), except WaitForServiceRequest when
// CanWaitWithoutBus is set. Failures are thrown as GpibException; IsAdapterFailure on one
// means the adapter itself is gone (unplugged, driver failed).
//
// Addresses here are GPIB primary addresses on this bus (1-30), not GpibAddress values.
public interface IGpibAdapter : IDisposable
{
    // Connects to the adapter if it isn't already. Called before every use, so an adapter
    // that was unplugged can come back when it's plugged in again.
    void EnsureOpen();

    // The timeout for every later exchange with this device, as a GpibTimeout code.
    void SetTimeout(int pad, int timeoutCode);

    // Sends the bytes with EOI on the last one, and no terminator added.
    void Write(int pad, byte[] data);

    // Reads until EOI (or the buffer is full), as text with any trailing CR/LF removed.
    string Read(int pad, int bufferSize);

    byte SerialPoll(int pad);

    // Selected Device Clear (SDC).
    void Clear(int pad);

    // Group Execute Trigger (GET), to this device only.
    void Trigger(int pad);

    // Which of these addresses have a listener: a bus-level check that doesn't need the
    // instrument's firmware to answer.
    IReadOnlySet<int> FindListeners(IReadOnlyCollection<int> pads);

    // True when the adapter can wait for SRQ without the bus (linux-gpib: ibwait on the
    // board). Otherwise the bus polls IsServiceRequested, taking the bus for each check.
    bool CanWaitWithoutBus { get; }

    // Blocks up to maxWait; true if SRQ is asserted. Only called when CanWaitWithoutBus.
    bool WaitForServiceRequest(TimeSpan maxWait, Func<bool> stopping);

    // The SRQ line right now.
    bool IsServiceRequested();

    // About the adapter, for the UI: e.g. its firmware version. Null until known.
    string? Description { get; }

    // What kind of adapter it is, for labels: "AR488", "Agilent 82357B".
    string Model { get; }
}
