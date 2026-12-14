namespace NetGpib.Core.Gpib;

// An instrument's address across all the adapters on the Pi, as one int: bus number * 100 +
// GPIB primary address. Bus 0 is the original 82357B, so everything saved before there was
// more than one bus (assignments, bench layouts, programmes, run history, recorded readings,
// /instrument/7 links) still means the same instrument. GPIB 25 on bus 1 is 125.
public static class GpibAddress
{
    public const int PerBus = 100;
    public const int MinPad = 1;
    public const int MaxPad = 30;

    public static int Of(int bus, int pad) => bus * PerBus + pad;
    public static int BusOf(int address) => address / PerBus;
    public static int PadOf(int address) => address % PerBus;

    // Bus names and adapter models for labels, set by GpibTransport. Static so that labels
    // can be made anywhere (error messages in drivers and streams) without passing it around.
    private static volatile IReadOnlyDictionary<int, (string Name, string Model)> _buses = new Dictionary<int, (string, string)>();

    internal static void SetBuses(IReadOnlyDictionary<int, (string Name, string Model)> buses) => _buses = buses;

    public static bool MultipleBuses => _buses.Count > 1;

    public static string BusName(int address) =>
        _buses.TryGetValue(BusOf(address), out var bus) ? bus.Name : $"Bus {BusOf(address)}";

    // The adapter: "AR488 · UTAH", or just the model when the bus name only repeats it
    // ("Agilent 82357B" for a bus named "82357B"). Null for an address on no known bus.
    public static string? Adapter(int address)
    {
        if (!_buses.TryGetValue(BusOf(address), out var bus))
            return null;
        return string.IsNullOrWhiteSpace(bus.Name) || bus.Model.Contains(bus.Name.Trim(), StringComparison.OrdinalIgnoreCase)
            ? bus.Model
            : $"{bus.Model} · {bus.Name}";
    }

    // "AR488 · UTAH · GPIB 23", "Agilent 82357B · GPIB 9".
    public static string Label(int address) =>
        Adapter(address) is { } adapter ? $"{adapter} · GPIB {PadOf(address)}" : $"GPIB {PadOf(address)}";

    // Compact, for chips and lists: "25", or "UTAH:25" when there are several buses.
    public static string ShortLabel(int address) =>
        MultipleBuses ? $"{BusName(address)}:{PadOf(address)}" : $"{PadOf(address)}";
}

// One adapter / bus, from the "Gpib:Buses" configuration section.
public sealed class GpibBusOptions
{
    // The bus number: part of every instrument address on it (see GpibAddress), so it must
    // never change once instruments on the bus have been saved anywhere.
    public int Id { get; set; }

    // Shown in the UI, e.g. "82357B" or "Bench B".
    public string Name { get; set; } = "";

    // "linux-gpib" (an adapter handled by linux-gpib, e.g. an Agilent 82357B), "ar488" or
    // "prologix" (a Prologix GPIB-ETHERNET).
    public string Kind { get; set; } = GpibBusKinds.LinuxGpib;

    // linux-gpib: the board index (gpib0 = 0, as set up in gpib.conf).
    public int Board { get; set; }

    // AR488: either the serial port, or (better) the name stored in the adapter with
    // ++id name: it's then found on whichever port it's plugged into. Fixed ports: use
    // /dev/serial/by-path/... (by-id names aren't unique for CH340 boards).
    public string? Port { get; set; }
    public string? IdName { get; set; }
    public int Baud { get; set; } = 115200;

    // Prologix GPIB-ETHERNET: its host name or IP address, and TCP port (1234 unless changed).
    public string? Host { get; set; }
    public int TcpPort { get; set; } = PrologixEthernetAdapter.DefaultPort;

    public static IReadOnlyList<GpibBusOptions> Default =>
        [new GpibBusOptions { Id = 0, Name = "82357B", Kind = GpibBusKinds.LinuxGpib, Board = 0 }];
}

public static class GpibBusKinds
{
    public const string LinuxGpib = "linux-gpib";
    public const string Ar488 = "ar488";
    public const string Prologix = "prologix";
}
