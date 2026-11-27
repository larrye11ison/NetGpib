namespace NetGpib.Core.Instruments.Streaming;

// One value in a reading, keyed like the instrument's catalog measurements ("reading" for a
// DMM, "primary"/"secondary" for the Fluke 45, "voltage"/"current" for a supply). Value is
// null when there's no usable number (overload); Raw is what the instrument sent for it, so a
// display can show the instrument's own digits.
public sealed record ReadingValue(string Key, double? Value, string Raw);

// Everything one measurement of an instrument produced, stamped when it was read off the bus.
public sealed record InstrumentReading(int Address, DateTimeOffset Time, IReadOnlyList<ReadingValue> Values)
{
    public ReadingValue? Find(string key) => Values.FirstOrDefault(v => v.Key == key);

    public static InstrumentReading Single(int address, string key, double? value, string raw) =>
        new(address, DateTimeOffset.Now, [new ReadingValue(key, value, raw)]);
}
