using System.Collections.Concurrent;
using System.IO.Ports;

namespace NetGpib.Core.Gpib;

// A serial port that could have an AR488 on it.
public sealed record SerialPortCandidate(
    // The device itself (/dev/ttyUSB1), which is what claims are keyed on.
    string Path,
    // How to find it again for as long as it stays in the same USB socket
    // (/dev/serial/by-path/...), or Path where there's no such name.
    string StablePath,
    // USB vendor:product, e.g. "1a86:7523" (CH340), if known.
    string? UsbId);

// The serial ports on the machine that an AR488 could be on: USB serial chips used by Arduino
// boards (CH340, FTDI, CP210x, the Arduino's own USB, the Pi Pico). Other serial devices are
// left alone, since finding adapters means opening the port and sending "++ver" - which no
// other device should be sent.
public static class SerialPortFinder
{
    private static readonly HashSet<string> ArduinoVendors = ["1a86", "0403", "10c4", "2341", "2a03", "2e8a", "1b4f", "239a"];

    public static IReadOnlyList<SerialPortCandidate> Candidates()
    {
        if (!OperatingSystem.IsLinux())
            return SerialPort.GetPortNames().Order().Select(p => new SerialPortCandidate(p, p, null)).ToList();

        // by-path names stay the same while the adapter stays in the same USB socket, and are
        // different for two identical boards (by-id names aren't: CH340s have no serial number).
        var stable = new Dictionary<string, string>();
        const string byPath = "/dev/serial/by-path";
        if (Directory.Exists(byPath))
        {
            foreach (var link in Directory.GetFiles(byPath))
                stable.TryAdd(RealPath(link), link);
        }

        var result = new List<SerialPortCandidate>();
        foreach (var device in Directory.GetFiles("/dev", "ttyUSB*").Concat(Directory.GetFiles("/dev", "ttyACM*")).Order())
        {
            var usbId = UsbIdOf(System.IO.Path.GetFileName(device));
            if (usbId is null || !ArduinoVendors.Contains(usbId.Split(':')[0]))
                continue;
            result.Add(new SerialPortCandidate(device, stable.GetValueOrDefault(device, device), usbId));
        }
        return result;
    }

    // The device a /dev/serial/... link points at (the path itself if it isn't a link).
    public static string RealPath(string path)
    {
        if (OperatingSystem.IsLinux() && LinuxRealPath(path) is { } real)
            return real;
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (IOException)
        {
            return path;
        }
    }

    // libc realpath: resolves every link along the way, as the kernel does. (.NET resolves a
    // relative link target against the path as written, which goes wrong in sysfs, where
    // /sys/class/tty/ttyUSB1 is itself a link and its "device" link points at "../../..".)
    private static string? LinuxRealPath(string path)
    {
        try
        {
            var result = realpath(path, IntPtr.Zero);
            if (result == IntPtr.Zero)
                return null;
            try { return System.Runtime.InteropServices.Marshal.PtrToStringUTF8(result); }
            finally { free(result); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern IntPtr realpath(string path, IntPtr resolved);

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern void free(IntPtr pointer);

    // vendor:product of the USB device a tty belongs to, from sysfs.
    private static string? UsbIdOf(string tty)
    {
        if (UsbDeviceDir(tty) is not { } dir)
            return null;
        try
        {
            return $"{File.ReadAllText(System.IO.Path.Combine(dir, "idVendor")).Trim()}:{File.ReadAllText(System.IO.Path.Combine(dir, "idProduct")).Trim()}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // This plugging-in of the USB device behind a serial port: its place on the bus plus the
    // number the kernel gives each new connection, so the same board unplugged and plugged back
    // in (or another board on the same /dev name) is a different instance. Null if unknown.
    public static string? InstanceOf(string path)
    {
        if (!OperatingSystem.IsLinux())
            return path;
        var tty = System.IO.Path.GetFileName(RealPath(path));
        if (UsbDeviceDir(tty) is not { } dir)
            return null;
        try
        {
            return $"{dir}#{File.ReadAllText(System.IO.Path.Combine(dir, "devnum")).Trim()}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The sysfs directory of the USB device a tty belongs to.
    private static string? UsbDeviceDir(string tty)
    {
        try
        {
            var dir = RealPath($"/sys/class/tty/{tty}/device");
            for (var i = 0; dir is not null && i < 5; i++, dir = System.IO.Path.GetDirectoryName(dir))
            {
                if (File.Exists(System.IO.Path.Combine(dir, "idVendor")))
                    return dir;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }
}

// Which serial ports are in use, and by what: a bus's adapter while it has the port open, or
// a search for adapters while it's asking one who it is. Opening an Arduino's port resets it,
// so nothing may open a port that's claimed - that would cut off a bus mid-reading.
public sealed class SerialPortClaims
{
    private readonly ConcurrentDictionary<string, string> _claims = new();

    // The claim's key (the device a link points at) when it's now ours, or null if it's taken.
    public string? TryClaim(string path, string owner)
    {
        var device = SerialPortFinder.RealPath(path);
        return _claims.TryAdd(device, owner) ? device : null;
    }

    // With the key TryClaim gave (not re-resolved: the link may be gone once it's unplugged).
    public void Release(string device, string owner) =>
        _claims.TryRemove(KeyValuePair.Create(device, owner));

    public bool IsClaimed(string path) => _claims.ContainsKey(SerialPortFinder.RealPath(path));

    // Held while a bus searches for its adapter by name, so two buses don't search at once:
    // each would open (and reset) the other's adapter and find its own port in use.
    public object SearchGate { get; } = new();

    // Which AR488 is on which port (its stored name, null if none, and the speed it answered
    // at), as last seen: searches go straight to the right port and skip other adapters'. Only
    // valid while the same plugging-in of the same device is there (SerialPortFinder.InstanceOf).
    private readonly ConcurrentDictionary<string, (string Instance, string? Name, int Baud)> _seen = new();

    public void Remember(string device, string? name, int baud)
    {
        if (SerialPortFinder.InstanceOf(device) is { } instance)
            _seen[device] = (instance, name, baud);
    }

    public (string? Name, int Baud)? Seen(string path)
    {
        var device = SerialPortFinder.RealPath(path);
        return _seen.TryGetValue(device, out var seen) && seen.Instance == SerialPortFinder.InstanceOf(device)
            ? (seen.Name, seen.Baud)
            : null;
    }
}
