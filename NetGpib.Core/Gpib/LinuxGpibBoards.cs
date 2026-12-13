using System.Text.RegularExpressions;

namespace NetGpib.Core.Gpib;

// The boards set up in linux-gpib's /etc/gpib.conf, and what hardware they are.
public static class LinuxGpibBoards
{
    // The interface sections of /etc/gpib.conf: board number (minor) and board type.
    public static IReadOnlyList<(int Board, string? Type)> FromConfig()
    {
        const string path = "/etc/gpib.conf";
        if (!File.Exists(path))
            return [];
        try
        {
            var text = Regex.Replace(File.ReadAllText(path), @"/\*.*?\*/", "", RegexOptions.Singleline);
            return Regex.Matches(text, @"interface\s*\{(?<body>[^}]*)\}")
                .Select(m => m.Groups["body"].Value)
                .Select(body => (
                    Board: Regex.Match(body, @"minor\s*=\s*(\d+)") is { Success: true } minor ? int.Parse(minor.Groups[1].Value) : -1,
                    Type: Regex.Match(body, "board_type\\s*=\\s*\"([^\"]*)\"") is { Success: true } type ? type.Groups[1].Value : (string?)null))
                .Where(b => b.Board >= 0)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The adapter's model, for labels: "Agilent 82357B" etc., from the board type in
    // gpib.conf and (Agilent: the A and the B share a driver) the USB product plugged in.
    public static string Model(int board)
    {
        var type = FromConfig().FirstOrDefault(b => b.Board == board).Type;
        if (type is null)
            return "linux-gpib";
        if (type.StartsWith("agilent_82357", StringComparison.OrdinalIgnoreCase))
        {
            var products = AgilentUsbProducts();
            return products.Contains("0718") ? "Agilent 82357B"
                : products.Contains("0107") ? "Agilent 82357A"
                : "Agilent 82357";
        }
        return type.ToLowerInvariant() switch
        {
            "ni_usb_b" => "NI GPIB-USB-B",
            "ni_pci" or "ni_pcie" => "NI PCI-GPIB",
            _ => type,
        };
    }

    // The USB product ids of the Agilent/Keysight (vendor 0957) devices plugged in.
    public static IReadOnlyList<string> AgilentUsbProducts()
    {
        const string devices = "/sys/bus/usb/devices";
        if (!Directory.Exists(devices))
            return [];
        var result = new List<string>();
        foreach (var dir in Directory.GetDirectories(devices))
        {
            try
            {
                var vendor = Path.Combine(dir, "idVendor");
                if (File.Exists(vendor) && File.ReadAllText(vendor).Trim() == "0957")
                    result.Add(File.ReadAllText(Path.Combine(dir, "idProduct")).Trim());
            }
            catch (IOException)
            {
            }
        }
        return result;
    }
}
