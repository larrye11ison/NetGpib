using System.IO.Ports;
using System.Text;

namespace NetGpib.Core.Gpib;

// An AR488 (Arduino GPIB controller, Prologix-style "++" commands) on a USB serial port.
// Written against the AR488 manual for firmware 0.53.04.
//
// How it's driven:
// - Settings: ++mode 1 (controller), ++auto 0 (only read when asked), ++eoi 1 / ++eos 2 (an LF
//   added to every command, with EOI. linux-gpib sends no LF, only EOI on the last byte, but
//   with ++eos 3 (nothing added) a 34401A never saw the end of a command from a 0.51.18 AR488;
//   with the LF it answered at once. LF + EOI is the standard ending; not yet tried through an
//   AR488 on the older meters (3478A, 199) or the EDC 522), ++eot_enable 1 / ++eot_char 4 (the adapter adds an EOT
//   byte when it sees EOI, so we know where a reply ends without waiting out a timeout - no
//   driver reads binary data, so EOT never turns up inside a reply).
// - Reads: "++read eoi", then everything up to that EOT. ++read_tmo_ms is the adapter's wait
//   for each character; when it gives up nothing more comes and no EOT, so our own wait
//   (the same plus a margin) runs out and the read fails as a timeout, like ibrd's.
// - Replies to ++ commands are lines. Some commands may print nothing at all (++fndl finding
//   no listeners, ++spoll timing out), so for those, and to get back in step after anything
//   went wrong, "++ver real" is sent after them: its answer always starts with "AR488", and
//   everything before it is the answer to the command.
// - The adapter keeps one current address and one read timeout, so ++addr / ++read_tmo_ms
//   are only sent when they change.
// - SRQ: no interrupt reaches the host, so GpibBus polls ++srq (CanWaitWithoutBus false).
// - If the port goes away (unplugged), every call fails as an adapter failure and the next
//   one tries to open it again, so plugging it back in brings the bus back.
// - Which port: either a fixed one, or found by the name stored in the adapter (++id name, set
//   when it was added): each serial port nothing else has open is asked until one answers with
//   that name. So it stays the same bus whichever USB socket it's plugged into, and identical
//   boards (CH340s have no serial number, so they share one /dev/serial/by-id name) are told
//   apart. Ports a bus has open are never touched (SerialPortClaims): opening resets the board.
public sealed class Ar488Adapter : IGpibAdapter
{
    private readonly string? _fixedPort;
    private string? _idName;
    private readonly int _baud;

    // The speeds AR488 firmware is built for here: the default, and a faster build. The
    // configured one is tried first; the other in case the adapter was reflashed since.
    public static readonly IReadOnlyList<int> KnownBauds = [115200, 500000];
    private int _openBaud;
    private readonly SerialPortClaims _claims;
    private readonly string _owner;

    // The port in use (or last tried / configured), for messages; its claim while open.
    private string _portName;
    private string? _claimedDevice;
    private long _nextSearch;

    public Ar488Adapter(string? port, string? idName, int baud, SerialPortClaims claims, string owner)
    {
        if (string.IsNullOrWhiteSpace(port) && string.IsNullOrWhiteSpace(idName))
            throw new ArgumentException("An AR488 needs a port or a name.");
        _fixedPort = string.IsNullOrWhiteSpace(port) ? null : port;
        _idName = string.IsNullOrWhiteSpace(idName) ? null : idName;
        _baud = baud;
        _openBaud = baud;
        _claims = claims;
        _owner = owner;
        _portName = _fixedPort ?? $"(the port of AR488 \"{_idName}\")";
    }

    // The port it's on, while open.
    public string? PortName => _port is null ? null : _portName;

    // The name stored in the adapter, once read (null: none set, or not open yet).
    public string? StoredName { get; private set; }
    private const byte Eot = 0x04;
    private const byte Esc = 0x1B;

    // The AR488's command buffer is 128 bytes; stay clear of it.
    private const int MaxLine = 120;

    // On top of ++read_tmo_ms: the serial link and the adapter's own processing.
    private const int ReplyMargin = 500;

    // How many bytes may be sent ahead of the adapter. The firmware handles one line per pass
    // of its main loop and leaves the rest in the Arduino's 64-byte serial receive buffer,
    // which nothing empties while it's busy (a GPIB transfer, or printing a reply): anything
    // beyond 64 bytes is lost (measured: 10 x "++ver real" in one write, 110 bytes, got 8
    // answers). So when lines sent since the adapter last answered would pass this, it's asked
    // ++ver first and its answer waited for. Replies always come before the next command is
    // sent, so this only comes up with several commands that have no reply in a row.
    private const int MaxAhead = 48;

    // How long a "4" after a reply's CR/LF must be followed by nothing to count as 0.53's
    // printed EOT (see Read).
    private const int EotDigitQuietMs = 20;
    // Bytes sent since the adapter last answered; lines not yet written to the port (sent in
    // one write when a reply is needed, or at the end of an operation); bytes received and not
    // used yet. On Linux .NET's serial port costs about 1 ms per read call, so reading a byte
    // at a time was slower than the adapter sends (0.9 kB/s against 3.1 kB/s): big replies
    // overflowed and lost data.
    private int _unconfirmed;
    private readonly List<byte> _tx = new();
    private readonly byte[] _rx = new byte[4096];
    private int _rxPos;
    private int _rxLen;

    // How long the adapter may be busy before it counts as lost. A transfer the bus doesn't
    // handshake (seen with no instruments connected) keeps the firmware busy for about 10 s,
    // after which it answers everything that was sent meanwhile. Closing the port doesn't
    // reliably reset the board, so giving up sooner only meets a still-busy adapter on reopening.
    private const int BusyLimitMs = 15000;

    // Asking a port who's there, after the 2 s reset wait: the boards here answer ++ver within
    // about 0.2 s of that. Also what a port at the wrong speed costs, so not much more.
    private const int ProbeLimitMs = 1500;

    // While an adapter found by name is missing, how often to look for it again.
    private const int SearchIntervalMs = 10000;

    private SerialPort? _port;
    private int _currentPad = -1;
    private int _currentTimeoutMs = -1;
    private readonly Dictionary<int, int> _timeouts = new();
    private bool _canFindListeners = true;
    private volatile string? _version;

    public string Model => "AR488";

    public string? Description
    {
        get
        {
            var name = StoredName is null ? "" : $" \"{StoredName}\"";
            var speed = _openBaud == 115200 ? "" : $" at {_openBaud} baud";
            return _version is null ? $"AR488{name} on {_portName}{speed}" : $"{_version}{name} on {_portName}{speed}";
        }
    }

    public void EnsureOpen()
    {
        if (_port is { IsOpen: true })
        {
            // Unplugged while it wasn't in use: its device node is gone (the port stays "open"
            // on a dead device, and reading it can wait forever).
            if (_claimedDevice is null || File.Exists(_claimedDevice))
                return;
            Console.Error.WriteLine($"GPIB: {_portName} was unplugged.");
        }
        Close();
        if (_fixedPort is not null)
        {
            GpibException? failure = null;
            foreach (var baud in BaudsToTry())
            {
                try
                {
                    _openBaud = baud;
                    OpenPort(_fixedPort, baud == _baud ? BusyLimitMs : ProbeLimitMs);
                    StoredName = QueryIdName();
                    Configure();
                    return;
                }
                catch (GpibException ex) when (ex.IsAdapterFailure)
                {
                    failure ??= ex;
                }
            }
            throw failure!;
        }

        // Found by name. Searching opens (and so resets) every free AR488-like port, so while
        // it's missing, only every few seconds - or at once when something was plugged in or out.
        var candidates = SerialPortFinder.Candidates();
        var plugged = string.Join("|", candidates.Select(c => SerialPortFinder.InstanceOf(c.Path)));
        if (Environment.TickCount64 < _nextSearch && plugged == _searchedWith)
            throw new GpibException($"No AR488 named \"{_idName}\" is plugged in", GpibException.AdapterGone);
        lock (_claims.SearchGate)
        {
            _searchedWith = plugged;
            _nextSearch = Environment.TickCount64 + SearchIntervalMs;
            // Where it was last seen first (at the speed it answered); then the other ports at
            // its configured speed, then at the other speed. Ports known to have another adapter
            // not at all. (An attempt at the wrong speed costs the port's reset plus the probe.)
            var seenHere = new List<(string Path, int Baud)>();
            var unknown = new List<string>();
            foreach (var c in candidates)
            {
                if (_claims.Seen(c.Path) is not { } s)
                    unknown.Add(c.Path);
                else if (string.Equals(s.Name, _idName, StringComparison.OrdinalIgnoreCase))
                    seenHere.Add((c.Path, s.Baud));
            }
            var attempts = seenHere.Concat(BaudsToTry().SelectMany(baud => unknown.Select(path => (Path: path, Baud: baud))));
            var notOurs = new HashSet<string>();
            foreach (var (path, baud) in attempts)
            {
                if (notOurs.Contains(path))
                    continue;
                try
                {
                    _openBaud = baud;
                    OpenPort(path, ProbeLimitMs);
                    StoredName = QueryIdName();
                    if (string.Equals(StoredName, _idName, StringComparison.OrdinalIgnoreCase))
                    {
                        _nextSearch = 0;
                        Configure();
                        return;
                    }
                    notOurs.Add(path);  // An AR488, but not this one.
                }
                catch (GpibException)
                {
                    // In use, not an AR488, or not at this speed.
                }
                Close();
            }
        }
        throw new GpibException($"No AR488 named \"{_idName}\" is plugged in", GpibException.AdapterGone);
    }

    // The serial devices plugged in at the last search (see EnsureOpen).
    private string? _searchedWith;

    private IEnumerable<int> BaudsToTry() => KnownBauds.Contains(_baud) ? [_baud, .. KnownBauds.Where(b => b != _baud)] : [_baud];

    // Who's on this port: its firmware version and stored name, or null if it isn't an AR488
    // (or the port is in use). Opening the port resets the board.
    public static (string Version, string? Name)? Identify(string port, int baud, SerialPortClaims claims)
    {
        using var adapter = new Ar488Adapter(port, null, baud, claims, "a search for adapters");
        try
        {
            adapter.OpenPort(port, ProbeLimitMs);
            return (adapter._version ?? "AR488", adapter.QueryIdName());
        }
        catch (GpibException)
        {
            return null;
        }
    }

    // Stores a new name in this (connected) adapter, and looks for it by that name from now on.
    // ++savecfg saves the adapter's other settings as its power-on defaults too (controller
    // mode, ++auto 0, EOT on): harmless here, since they're set on every connect anyway.
    public void Rename(string name)
    {
        if (!IsValidName(name))
            throw new ArgumentException("An AR488 name is 1-15 letters, digits, '-' or '_'.");
        Run(-1, () =>
        {
            SendLine($"++id name {name}");
            Sync();
            SendLine("++savecfg");
            Sync();
            var stored = QueryIdName();
            if (!string.Equals(stored, name, StringComparison.Ordinal))
                throw new GpibException($"The AR488 on {_portName} didn't keep the name \"{name}\" (firmware 0.53 or later stores names)", GpibException.InvalidArgument);
            StoredName = stored;
            if (_idName is not null)
                _idName = name;
        });
    }

    // Stores a name in the adapter on this port (++id name, saved with ++savecfg), so it can be
    // found by name from now on. Up to 15 characters, no spaces.
    public static void StoreName(string port, int baud, SerialPortClaims claims, string name)
    {
        if (!IsValidName(name))
            throw new ArgumentException("An AR488 name is 1-15 letters, digits, '-' or '_'.");
        using var adapter = new Ar488Adapter(port, null, baud, claims, "naming an adapter");
        adapter.OpenPort(port, ProbeLimitMs);
        adapter.SendLine($"++id name {name}");
        adapter.Sync();
        adapter.SendLine("++savecfg");
        adapter.Sync();
        if (!string.Equals(adapter.QueryIdName(), name, StringComparison.Ordinal))
            throw new GpibException($"The AR488 on {port} didn't keep the name \"{name}\" (firmware 0.53 or later stores names)", GpibException.InvalidArgument);
    }

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 15 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Opens the port and waits for the AR488 on it to answer (after the reset that opening
    // causes). The port is claimed while open.
    private void OpenPort(string path, int limitMs)
    {
        _claimedDevice = _claims.TryClaim(path, _owner)
            ?? throw new GpibException($"{path} is in use", GpibException.AdapterGone);
        _portName = path;
        try
        {
            var port = new SerialPort(path, _openBaud, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                // Reads have their own deadlines (ReadByte).
                ReadTimeout = SerialPort.InfiniteTimeout,
                WriteTimeout = 2000,
                Encoding = Encoding.Latin1,
                NewLine = "\n",
            };
            port.Open();
            _port = port;
            _currentPad = -1;
            _currentTimeoutMs = -1;
            StoredName = null;

            // An Uno or Nano resets when the port is opened, but not at once: the firmware that
            // was already running can still answer in the first few ms, and anything sent after
            // that is lost to the bootloader (seen on a CH340 Uno clone: ++ver answered at 9 ms,
            // then the settings vanished). So wait out the reset before saying anything, then
            // ask for the version until it answers. Costs 2 s, only when the port is opened.
            Thread.Sleep(2000);
            var until = Environment.TickCount64 + limitMs;
            while (true)
            {
                DiscardInput();
                SendLine("++ver real", guard: false);
                if (TryReadUntilVersion(800, out _, out var version))
                {
                    _version = version;
                    return;
                }
                if (Environment.TickCount64 >= until)
                    throw new GpibException($"No AR488 answering on {_portName} (no reply to ++ver)", GpibException.AdapterGone);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            Close();
            throw new GpibException($"Couldn't open the AR488 on {_portName}: {ex.Message}", GpibException.AdapterGone);
        }
        catch
        {
            Close();
            throw;
        }
    }

    // The settings everything here relies on (see the top).
    private void Configure()
    {
        try
        {
            foreach (var setting in new[] { "++mode 1", "++auto 0", "++eoi 1", "++eos 2", "++eot_enable 1", $"++eot_char {Eot}", "++srqauto 0" })
            {
                // One at a time, each confirmed by a round trip: some keep the firmware busy (++mode
                // re-initialises the bus) and whatever arrives meanwhile can be lost.
                SendLine(setting);
                Sync();
            }
            Console.Error.WriteLine($"GPIB: {Description} ready.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            Close();
            throw new GpibException($"Lost the AR488 on {_portName}: {ex.Message}", GpibException.AdapterGone);
        }
        catch
        {
            Close();
            throw;
        }
    }

    // The name stored in the adapter (++id name), or null if none is set or the firmware has
    // no names (0.51 answers something else).
    private string? QueryIdName()
    {
        SendLine("++id name");
        var name = Sync().FirstOrDefault();
        name = name is not null && IsValidName(name) ? name : null;
        if (_claimedDevice is { } device)
            _claims.Remember(device, name, _openBaud);
        return name;
    }

    public void SetTimeout(int pad, int timeoutCode)
    {
        var ms = GpibTimeout.ToMilliseconds(timeoutCode);
        _timeouts[pad] = (int)Math.Clamp(double.IsInfinity(ms) ? 32000 : Math.Ceiling(ms), 1, 32000);
    }

    public void Write(int pad, byte[] data) => Run(pad, () =>
    {
        var line = new List<byte>(data.Length + 8);
        foreach (var b in data)
        {
            if (b is (byte)'\r' or (byte)'\n' or Esc or (byte)'+')
                line.Add(Esc);
            line.Add(b);
        }
        if (line.Count > MaxLine)
            throw new GpibException($"Command too long for the AR488 ({data.Length} bytes)", GpibException.InvalidArgument);
        line.Add((byte)'\n');
        Trace($">> data {Encoding.Latin1.GetString(data)}");
        Send(line.ToArray());
    });

    public string Read(int pad, int bufferSize) => Run(pad, () =>
    {
        var timeout = ApplyTimeout(pad);
        SendLine("++read eoi");
        var reply = new List<byte>();
        var previous = -1;
        while (true)
        {
            var b = ReadByte(timeout + ReplyMargin);
            if (b < 0)
                throw Timeout(pad, "read");
            if (b == Eot)
                break;
            // 0.53.46 prints the EOT character as a decimal number ("4") instead of sending the
            // byte (AR488_GPIBbus.cpp: dataStream.print(cfg.eot_ch)). After a reply's CR/LF, a
            // "4" with nothing following it is that.
            if (b == '0' + Eot && previous is '\r' or '\n' && ReadByte(EotDigitQuietMs) is var next)
            {
                if (next < 0)
                    break;
                if (reply.Count < bufferSize)
                    reply.Add((byte)b);
                b = next;
                if (b == Eot)
                    break;
            }
            if (reply.Count < bufferSize)
                reply.Add((byte)b);
            previous = b;
        }
        return Encoding.ASCII.GetString(reply.ToArray()).TrimEnd('\r', '\n');
    });

    public byte SerialPoll(int pad) => Run(pad, () =>
    {
        var timeout = ApplyTimeout(pad);
        SendLine("++spoll");
        return (byte)(ReadNumber(timeout + ReplyMargin, 255) ?? throw Timeout(pad, "serial poll"));
    });

    public void Clear(int pad) => Run(pad, () => SendLine("++clr"));

    public void Trigger(int pad) => Run(pad, () => SendLine("++trg"));

    public IReadOnlySet<int> FindListeners(IReadOnlyCollection<int> pads) => Run(-1, () =>
    {
        if (pads.Count == 0)
            return new HashSet<int>();
        if (!_canFindListeners)
            return PollForListeners(pads);
        SendLine("++fndl " + string.Join(",", pads));
        var lines = Sync();
        // 0.53.46 leaves the bus addressed oddly after ++fndl: the next exchange always failed
        // (a 34401A never answered the *IDN? after a scan) unless the bus was unaddressed first.
        SendLine("++unl");
        var found = new HashSet<int>();
        foreach (var line in lines)
        {
            // Older firmware without ++fndl: treat every address as possibly occupied (the scan
            // then asks each one, which is slower but works).
            if (line.StartsWith("Unrecognized", StringComparison.OrdinalIgnoreCase))
            {
                _canFindListeners = false;
                Console.Error.WriteLine($"GPIB: the AR488 on {_portName} doesn't know ++fndl (firmware before 0.53); finding instruments by serial poll instead.");
                return PollForListeners(pads);
            }

            // A comma-separated list, with listeners on secondary addresses as "pri:sec". Any
            // other text is a message, e.g. "Transmit failed!" from 0.53 when nothing on the
            // bus handshakes (no instruments on, or no cable): nobody there.
            var items = line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            // Only addresses asked about: a late reply to an earlier command (++srq's "0") can
            // turn up here too.
            var listed = items.Select(i => int.TryParse(i.Split(':')[0], out var p) ? p : -1).ToList();
            if (listed.Count > 0 && listed.All(p => p >= 0))
                found.UnionWith(listed.Where(pads.Contains));
        }
        return found;
    });

    // Firmware without ++fndl (0.51 has none): an instrument answers a serial poll within a
    // few ms, an empty address doesn't answer at all, so poll each one with a short timeout
    // (~0.3 s for each empty address). Polling clears a pending SRQ, but this only runs for
    // scans and listener checks.
    private HashSet<int> PollForListeners(IReadOnlyCollection<int> pads)
    {
        const int pollTimeoutMs = 100;
        var found = new HashSet<int>();
        foreach (var pad in pads)
        {
            if (pad != _currentPad)
            {
                SendLine($"++addr {pad}");
                _currentPad = pad;
            }
            if (_currentTimeoutMs != pollTimeoutMs)
            {
                SendLine($"++read_tmo_ms {pollTimeoutMs}");
                _currentTimeoutMs = pollTimeoutMs;
            }
            SendLine("++spoll");
            if (ReadNumber(pollTimeoutMs + 200, 255) is not null)
                found.Add(pad);
        }
        return found;
    }

    public bool CanWaitWithoutBus => false;

    public bool WaitForServiceRequest(TimeSpan maxWait, Func<bool> stopping) =>
        throw new NotSupportedException("The AR488 has to be polled for SRQ.");

    public bool IsServiceRequested() => Run(-1, () =>
    {
        SendLine("++srq");
        return (ReadNumber(1000, 1) ?? throw Timeout(-1, "SRQ check")) == 1;
    });

    // ------------------------------------------------------------------ plumbing

    private SerialPort Port => _port ?? throw new GpibException($"The AR488 on {_portName} isn't open", GpibException.AdapterGone);

    // Runs one operation addressed to pad (-1: none), getting back in step if it fails.
    private T Run<T>(int pad, Func<T> operation)
    {
        EnsureOpen();
        try
        {
            if (pad >= 0 && pad != _currentPad)
            {
                SendLine($"++addr {pad}");
                _currentPad = pad;
            }
            var result = operation();
            Flush();
            return result;
        }
        catch (GpibException ex) when (!ex.IsAdapterFailure)
        {
            Resync();
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            Close();
            throw new GpibException($"Lost the AR488 on {_portName}: {ex.Message}", GpibException.AdapterGone);
        }
    }

    private void Run(int pad, Action operation) => Run(pad, () => { operation(); return true; });

    private int ApplyTimeout(int pad)
    {
        var ms = _timeouts.GetValueOrDefault(pad, 3000);
        if (ms != _currentTimeoutMs)
        {
            SendLine($"++read_tmo_ms {ms}");
            _currentTimeoutMs = ms;
        }
        return ms;
    }

    // After a failure: stop anything still coming (++ver also interrupts a read that's still
    // going) and throw it away. If even that gets no answer, the adapter is treated as lost.
    private void Resync()
    {
        try
        {
            Sync();
        }
        catch (GpibException)
        {
            Close();
        }
    }

    // Sends "++ver real" and returns the lines received before its answer.
    private List<string> Sync()
    {
        SendLine("++ver real", guard: false);
        if (TryReadUntilVersion(BusyLimitMs, out var before, out var version))
        {
            _version = version;
            return before;
        }
        throw new GpibException($"The AR488 on {_portName} stopped answering", GpibException.AdapterGone);
    }

    private bool TryReadUntilVersion(int timeoutMs, out List<string> before, out string? version)
    {
        before = new List<string>();
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var line = ReadLine((int)Math.Max(1, until - Environment.TickCount64));
            if (line is null)
                break;
            if (line.StartsWith("AR488", StringComparison.OrdinalIgnoreCase))
            {
                version = line;
                return true;
            }
            before.Add(line);
        }
        version = null;
        return false;
    }

    private void SendLine(string command, bool guard = true)
    {
        Trace($">> {command}");
        Send(Encoding.ASCII.GetBytes(command + "\n"), guard);
    }

    // Queues a line (written by Flush). guard: first make sure the adapter has room for it
    // (see MaxAhead); off for the ++ver that does that.
    private void Send(byte[] line, bool guard = true)
    {
        if (guard && _unconfirmed > 0 && _unconfirmed + line.Length > MaxAhead)
            Sync();
        _tx.AddRange(line);
        _unconfirmed += line.Length;
    }

    private void Flush()
    {
        if (_tx.Count == 0)
            return;
        var bytes = _tx.ToArray();
        _tx.Clear();
        var write = Port.BaseStream.WriteAsync(bytes, 0, bytes.Length);
        try
        {
            if (!write.Wait(WriteLimitMs))
                throw Stuck("write");
        }
        catch (AggregateException ex) when (ex.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
        }
    }

    // On top of a read's own timeout, how long a read that neither returned data nor gave up
    // may take before the port counts as dead; and how long a write may take at all.
    private const int StuckMarginMs = 2000;
    private const int WriteLimitMs = 3000;

    // The port's I/O never finished (its device is gone): give up on the port, without waiting
    // on it again, so the next use searches for the adapter afresh.
    private GpibException Stuck(string what)
    {
        Console.Error.WriteLine($"GPIB: a {what} on {_portName} never finished; treating the AR488 as unplugged.");
        var port = _port;
        _port = null;
        Close();
        if (port is not null)
            _ = Task.Run(() => { try { port.Dispose(); } catch { } });
        return new GpibException($"Lost the AR488 on {_portName}: it stopped responding (unplugged?)", GpibException.AdapterGone);
    }

    private void DiscardInput()
    {
        Port.DiscardInBuffer();
        _rxPos = _rxLen = 0;
        _unconfirmed = 0;
    }

    // A line without its CR/LF, skipping blank ones (EOT bytes left over are dropped too);
    // null if none arrives in time.
    private string? ReadLine(int timeoutMs)
    {
        var line = new StringBuilder();
        var until = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var b = ReadByte((int)Math.Max(1, until - Environment.TickCount64));
            if (b < 0)
                return null;
            if (b == '\n')
            {
                var text = line.ToString().Trim('\r', ' ', (char)Eot);
                if (text.Length > 0)
                    return text;
                line.Clear();
                continue;
            }
            line.Append((char)b);
        }
    }

    // The next line that's a number from 0 to max, skipping any messages the adapter printed
    // (e.g. "Transmit failed!"); null if none arrives in time.
    private int? ReadNumber(int timeoutMs, int max)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var line = ReadLine((int)Math.Max(1, until - Environment.TickCount64));
            if (line is null)
                return null;
            if (int.TryParse(line, out var n) && n >= 0 && n <= max)
                return n;
            Console.Error.WriteLine($"GPIB: AR488 on {_portName} said \"{line}\"");
        }
        return null;
    }

    // One byte, or -1 if none arrives in time. Anything waiting to be sent goes first. Reads
    // whatever has arrived in one go (see _rx).
    private int ReadByte(int timeoutMs)
    {
        if (_rxPos == _rxLen)
        {
            Flush();
            _rxPos = _rxLen = 0;
            var stream = Port.BaseStream;
            var timeout = Math.Max(1, timeoutMs);
            using var cancel = new CancellationTokenSource(timeout);
            var read = stream.ReadAsync(_rx, 0, _rx.Length, cancel.Token);
            int count;
            try
            {
                // The token ends the wait when nothing arrives; the port should finish the read
                // either way. If it does neither, its I/O is stuck: the USB device was unplugged
                // (seen on the Pi: a read on a pulled-out Uno never returned, holding the bus).
                if (!read.Wait(timeout + StuckMarginMs))
                    throw Stuck("read");
                count = read.Result;
            }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException or TimeoutException)
            {
                return -1;
            }
            catch (AggregateException ex) when (ex.InnerException is { } inner)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
                throw;
            }
            if (count <= 0)
                return -1;
            _rxLen = count;
            // It answered, so everything sent before has been taken in.
            _unconfirmed = 0;
        }
        var b = _rx[_rxPos++];
        if (TraceOn) Trace(b is >= 32 and < 127 ? $"<< {(char)b}" : $"<< 0x{b:X2}");
        return b;
    }

    // Every byte to and from the adapter on stderr, when NETGPIB_AR488_TRACE is set.
    private static readonly bool TraceOn = Environment.GetEnvironmentVariable("NETGPIB_AR488_TRACE") is not null;

    private static void Trace(string text)
    {
        if (TraceOn)
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} AR488 {text}");
    }

    private static GpibException Timeout(int pad, string what) =>
        new($"AR488 {what} timed out for pad {pad}{GpibException.Explain(GpibException.Aborted)}", GpibException.Aborted);

    private void Close()
    {
        var port = _port;
        _port = null;
        _currentPad = -1;
        _currentTimeoutMs = -1;
        _tx.Clear();
        _rxPos = _rxLen = 0;
        _unconfirmed = 0;
        if (port is not null)
        {
            // Closing a port whose device is gone can hang too: wait a little, not forever.
            var name = _portName;
            var closing = Task.Run(() =>
            {
                try { port.Dispose(); }
                catch (Exception ex) { Console.Error.WriteLine($"GPIB: closing {name}: {ex.Message}"); }
            });
            if (!closing.Wait(2000))
                Console.Error.WriteLine($"GPIB: closing {name} didn't finish; left to finish by itself.");
        }
        if (_claimedDevice is { } device)
        {
            _claimedDevice = null;
            _claims.Release(device, _owner);
        }
    }

    public void Dispose() => Close();
}
