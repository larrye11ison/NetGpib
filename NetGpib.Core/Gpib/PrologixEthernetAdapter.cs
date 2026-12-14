using System.Net.Sockets;
using System.Text;

namespace NetGpib.Core.Gpib;

// A Prologix GPIB-ETHERNET controller, reached over TCP (port 1234) by host name or IP address.
// Written against the Prologix GPIB-ETHERNET manual (1.6.6.0) and firmware 01.06.06.00.
//
// It speaks the same "++" commands as the AR488 (which copied them), so it's driven the same way:
// - Settings: ++mode 1 (controller), ++auto 0 (only read when asked), ++eoi 1 / ++eos 2 (LF +
//   EOI at the end of every command), ++eot_enable 1 / ++eot_char 4 (an EOT byte after the
//   character that came with EOI, so a reply's end is known without waiting out a timeout).
// - ++savecfg 0 first, on every connect: otherwise each ++addr and ++read_tmo_ms is written to
//   its EEPROM, which wears out. (It's always back on after a power-up, so it's never saved.)
// - Reads: "++read eoi", then everything up to the EOT. ++read_tmo_ms is the controller's wait
//   between characters, at most 3000 ms; for longer instrument timeouts, ++read is sent again
//   each time the controller has given up without receiving anything, until the instrument's
//   own timeout has passed.
// - Replies to ++ commands are lines. Some print nothing (++spoll at an address with no
//   instrument), so after those "++ver" is sent too: its answer always starts with "Prologix",
//   and everything before it is the answer to the command. The same gets back in step after
//   anything went wrong.
// - It has no ++fndl, so listeners are found by serial polling each address with a short timeout.
// - SRQ: polled with ++srq (CanWaitWithoutBus false), like the AR488.
// - It serves one TCP connection at a time. Another program usually can't connect while the bus
//   has it, but sometimes its connection is taken and the bus's closed. The bus keeps its connection open; one the controller closed is
//   noticed before use and made again. One that broke without a word (network, power cycle)
//   fails the call it was in, and the next call connects again; one idle for a while is checked
//   with a ++ver before it's used.
public sealed class PrologixEthernetAdapter : IGpibAdapter
{
    public const int DefaultPort = 1234;

    private const byte Eot = 0x04;
    private const byte Esc = 0x1B;

    // The controller's longest ++read_tmo_ms.
    private const int MaxDeviceTimeoutMs = 3000;

    // The controller's command buffer isn't documented; no driver sends anything near this.
    private const int MaxLine = 240;

    // On top of ++read_tmo_ms: the network and the controller's own processing (a round trip on
    // the LAN is about 4 ms).
    private const int ReplyMargin = 400;

    // Waiting for ++ver's answer: the controller may first finish a read it's still doing.
    private const int SyncLimitMs = MaxDeviceTimeoutMs + 2000;

    private const int ConnectLimitMs = 3000;

    // After a connection attempt failed, how long before trying again (meanwhile calls fail at
    // once rather than each waiting for the network).
    private const int RetryIntervalMs = 5000;

    // A connection unused for this long is checked (++ver) before use, and remade if it's dead.
    private const int IdleCheckMs = 10000;

    // Serial poll timeout when looking for listeners: instruments answer within a few ms.
    private const int FindTimeoutMs = 50;

    private readonly string _host;
    private readonly int _port;
    private Socket? _socket;
    private long _retryAt;
    private string? _lastFailure;
    private long _lastTraffic;

    private int _currentPad = -1;
    private int _currentTimeoutMs = -1;
    private readonly Dictionary<int, int> _timeouts = new();
    private volatile string? _version;

    private readonly List<byte> _tx = new();
    private readonly byte[] _rx = new byte[4096];
    private int _rxPos;
    private int _rxLen;

    public PrologixEthernetAdapter(string host, int port = DefaultPort)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("A Prologix GPIB-ETHERNET needs a host name or IP address.");
        _host = host.Trim();
        _port = port <= 0 ? DefaultPort : port;
    }

    public string Model => "Prologix";

    public string Where => _port == DefaultPort ? _host : $"{_host}:{_port}";

    public string? Description => _version is null ? $"Prologix GPIB-ETHERNET at {Where}" : $"{_version} at {Where}";

    // Connects, checks that a Prologix answers, and returns its version (or null if it isn't
    // one, or can't be reached: the reason in error). For adding one from the Adapters page.
    public static string? Identify(string host, int port, out string? error)
    {
        using var adapter = new PrologixEthernetAdapter(host, port);
        try
        {
            adapter.EnsureOpen();
            error = null;
            return adapter._version;
        }
        catch (GpibException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public void EnsureOpen()
    {
        // Closed by the controller (something else connected to it, or it was reset): readable
        // with nothing to read.
        if (_socket is { } open && open.Poll(0, SelectMode.SelectRead) && open.Available == 0)
        {
            Console.Error.WriteLine($"GPIB: the Prologix at {Where} closed the connection (something else connected to it?); connecting again.");
            Close();
        }
        if (_socket is not null)
        {
            if (Environment.TickCount64 - _lastTraffic < IdleCheckMs)
                return;
            // Unused for a while: the controller may have been switched off or reset since, and
            // the connection only finds out when it's used. Ask it something harmless first.
            try
            {
                Sync(1500);
                Flush();
                return;
            }
            catch (Exception ex) when (ex is GpibException or IOException or SocketException or ObjectDisposedException)
            {
                Console.Error.WriteLine($"GPIB: the connection to the Prologix at {Where} had gone; connecting again.");
                Close();
            }
        }
        if (Environment.TickCount64 < _retryAt)
            throw new GpibException(_lastFailure ?? $"Can't reach the Prologix at {Where}", GpibException.AdapterGone);
        try
        {
            Connect();
            _retryAt = 0;
            _lastFailure = null;
        }
        catch (GpibException ex)
        {
            Close();
            _retryAt = Environment.TickCount64 + RetryIntervalMs;
            _lastFailure = ex.Message.Replace($" (iberr={ex.IbErr})", "");
            throw;
        }
    }

    private void Connect()
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = 3000 };
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            var connect = socket.ConnectAsync(_host, _port);
            if (!connect.Wait(ConnectLimitMs))
                throw new GpibException(
                    $"No answer from the Prologix at {Where} (switched off, or not on the network?)",
                    GpibException.AdapterGone);
        }
        catch (AggregateException ex) when (ex.InnerException is SocketException se)
        {
            socket.Dispose();
            throw new GpibException($"Couldn't connect to the Prologix at {Where}: {se.Message}", GpibException.AdapterGone);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _socket = socket;
        _currentPad = -1;
        _currentTimeoutMs = -1;
        try
        {
            // Not saving settings first, so the ones below (and every ++addr after) don't wear
            // out its EEPROM.
            SendLine("++savecfg 0");
            Sync(SyncLimitMs);
            if (_version is null || !_version.StartsWith("Prologix", StringComparison.OrdinalIgnoreCase))
                throw new GpibException($"What's at {Where} isn't a Prologix GPIB-ETHERNET", GpibException.AdapterGone);
            foreach (var setting in new[] { "++mode 1", "++auto 0", "++eoi 1", "++eos 2", "++eot_enable 1", $"++eot_char {Eot}" })
                SendLine(setting);
            Sync(SyncLimitMs);
            Flush();
            Console.Error.WriteLine($"GPIB: {Description} ready.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new GpibException($"Lost the Prologix at {Where}: {ex.Message}", GpibException.AdapterGone);
        }
    }

    public void SetTimeout(int pad, int timeoutCode)
    {
        var ms = GpibTimeout.ToMilliseconds(timeoutCode);
        _timeouts[pad] = (int)Math.Clamp(double.IsInfinity(ms) ? 60000 : Math.Ceiling(ms), 1, 60000);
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
            throw new GpibException($"Command too long for the Prologix ({data.Length} bytes)", GpibException.InvalidArgument);
        line.Add((byte)'\n');
        Trace($">> data {Encoding.Latin1.GetString(data)}");
        _tx.AddRange(line);
    });

    public string Read(int pad, int bufferSize) => Run(pad, () =>
    {
        var total = _timeouts.GetValueOrDefault(pad, 3000);
        var deviceTimeout = ApplyTimeout(Math.Min(total, MaxDeviceTimeoutMs));
        var deadline = Environment.TickCount64 + total + ReplyMargin;
        SendLine("++read eoi");
        var reply = new List<byte>();
        var received = false;
        while (true)
        {
            var b = ReadByte(deviceTimeout + ReplyMargin);
            if (b < 0)
            {
                // The controller gave up after ++read_tmo_ms. If nothing at all came and the
                // instrument's own timeout is longer, ask it to read again.
                if (!received && Environment.TickCount64 + deviceTimeout < deadline)
                {
                    SendLine("++read eoi");
                    continue;
                }
                throw Timeout(pad, "read");
            }
            received = true;
            if (b == Eot)
                break;
            if (reply.Count < bufferSize)
                reply.Add((byte)b);
        }
        return Encoding.ASCII.GetString(reply.ToArray()).TrimEnd('\r', '\n');
    });

    public byte SerialPoll(int pad) => Run(pad, () =>
    {
        ApplyTimeout(Math.Min(_timeouts.GetValueOrDefault(pad, 3000), MaxDeviceTimeoutMs));
        SendLine("++spoll");
        // Nothing comes back at all when the instrument doesn't answer: ++ver says when that is.
        var status = Sync(SyncLimitMs).Select(ParseStatus).FirstOrDefault(s => s is not null);
        return (byte)(status ?? throw Timeout(pad, "serial poll"));
    });

    public void Clear(int pad) => Run(pad, () => SendLine("++clr"));

    public void Trigger(int pad) => Run(pad, () => SendLine("++trg"));

    // Each address serial polled with a short timeout, all in one go: "++spoll N" then "++ver"
    // for each, so the answers (or the lack of one) are told apart by the ++ver lines between
    // them. About FindTimeoutMs for each address with nothing at it. Polling clears a pending
    // SRQ, but this only runs for scans and listener checks.
    public IReadOnlySet<int> FindListeners(IReadOnlyCollection<int> pads) => Run(-1, () =>
    {
        var found = new HashSet<int>();
        if (pads.Count == 0)
            return found;
        ApplyTimeout(FindTimeoutMs);
        var order = pads.ToList();
        foreach (var pad in order)
        {
            SendLine($"++spoll {pad}");
            SendLine("++ver");
        }
        // ++spoll with an address may leave it as the current one.
        _currentPad = -1;
        foreach (var pad in order)
        {
            if (!TryReadUntilVersion(SyncLimitMs, out var before))
                throw new GpibException($"The Prologix at {Where} stopped answering", GpibException.AdapterGone);
            if (before.Any(line => ParseStatus(line) is not null))
                found.Add(pad);
        }
        return found;
    });

    public bool CanWaitWithoutBus => false;

    public bool WaitForServiceRequest(TimeSpan maxWait, Func<bool> stopping) =>
        throw new NotSupportedException("The Prologix has to be polled for SRQ.");

    public bool IsServiceRequested() => Run(-1, () =>
    {
        SendLine("++srq");
        var until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until)
        {
            var line = ReadLine((int)Math.Max(1, until - Environment.TickCount64));
            if (line is null)
                break;
            if (line is "0" or "1")
                return line == "1";
            Console.Error.WriteLine($"GPIB: Prologix at {Where} said \"{line}\"");
        }
        throw Timeout(-1, "SRQ check");
    });

    // ------------------------------------------------------------------ plumbing

    private static int? ParseStatus(string line) =>
        int.TryParse(line, out var n) && n is >= 0 and <= 255 ? n : null;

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
        catch (GpibException)
        {
            Close();
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            Close();
            throw new GpibException($"Lost the Prologix at {Where}: {ex.Message}", GpibException.AdapterGone);
        }
    }

    private void Run(int pad, Action operation) => Run(pad, () => { operation(); return true; });

    private int ApplyTimeout(int ms)
    {
        ms = Math.Clamp(ms, 1, MaxDeviceTimeoutMs);
        if (ms != _currentTimeoutMs)
        {
            SendLine($"++read_tmo_ms {ms}");
            _currentTimeoutMs = ms;
        }
        return ms;
    }

    // After a failure: let anything still coming arrive and throw it away. If even that gets
    // no answer, the connection is dropped (the next call connects again).
    private void Resync()
    {
        try
        {
            Sync(SyncLimitMs);
        }
        catch (Exception ex) when (ex is GpibException or IOException or SocketException or ObjectDisposedException)
        {
            Close();
        }
    }

    // Sends "++ver" and returns the lines received before its answer.
    private List<string> Sync(int limitMs)
    {
        SendLine("++ver");
        if (TryReadUntilVersion(limitMs, out var before))
            return before;
        throw new GpibException($"The Prologix at {Where} stopped answering", GpibException.AdapterGone);
    }

    private bool TryReadUntilVersion(int timeoutMs, out List<string> before)
    {
        before = new List<string>();
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var line = ReadLine((int)Math.Max(1, until - Environment.TickCount64));
            if (line is null)
                break;
            if (line.StartsWith("Prologix", StringComparison.OrdinalIgnoreCase))
            {
                _version = line;
                return true;
            }
            before.Add(line);
        }
        return false;
    }

    private void SendLine(string command)
    {
        Trace($">> {command}");
        _tx.AddRange(Encoding.ASCII.GetBytes(command + "\n"));
    }

    private Socket Socket => _socket ?? throw new GpibException($"Not connected to the Prologix at {Where}", GpibException.AdapterGone);

    private void Flush()
    {
        if (_tx.Count == 0)
            return;
        var bytes = _tx.ToArray();
        _tx.Clear();
        var sent = 0;
        while (sent < bytes.Length)
            sent += Socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
        _lastTraffic = Environment.TickCount64;
    }

    // A line without its CR/LF, skipping blank ones (and stray EOT bytes); null if none arrives
    // in time.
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

    // One byte, or -1 if none arrives in time. Anything waiting to be sent goes first.
    private int ReadByte(int timeoutMs)
    {
        if (_rxPos == _rxLen)
        {
            Flush();
            _rxPos = _rxLen = 0;
            var socket = Socket;
            if (!socket.Poll(Math.Max(1, timeoutMs) * 1000, SelectMode.SelectRead))
                return -1;
            var count = socket.Receive(_rx, 0, _rx.Length, SocketFlags.None);
            if (count <= 0)
                throw new IOException("the controller closed the connection");
            _rxLen = count;
            _lastTraffic = Environment.TickCount64;
        }
        var b = _rx[_rxPos++];
        if (TraceOn) Trace(b is >= 32 and < 127 ? $"<< {(char)b}" : $"<< 0x{b:X2}");
        return b;
    }

    // Every byte to and from the controller on stderr, when NETGPIB_PROLOGIX_TRACE is set.
    private static readonly bool TraceOn = Environment.GetEnvironmentVariable("NETGPIB_PROLOGIX_TRACE") is not null;

    private void Trace(string text)
    {
        if (TraceOn)
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} Prologix {_host} {text}");
    }

    private GpibException Timeout(int pad, string what) =>
        new($"Prologix {what} timed out for pad {pad}{GpibException.Explain(GpibException.Aborted)}", GpibException.Aborted);

    private void Close()
    {
        var socket = _socket;
        _socket = null;
        _currentPad = -1;
        _currentTimeoutMs = -1;
        _tx.Clear();
        _rxPos = _rxLen = 0;
        if (socket is null)
            return;
        try { socket.Shutdown(SocketShutdown.Both); } catch { }
        socket.Dispose();
    }

    public void Dispose() => Close();
}
