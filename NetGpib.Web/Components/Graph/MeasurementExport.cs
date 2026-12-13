using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace NetGpib.Web.Components.Graph;

// The recorded readings (everything still kept, not just what the graph shows) as CSV or an
// Excel workbook. Both are streamed from the file, so long recordings - millions of readings -
// don't need to fit in memory.
//
//   CSV: one row per reading, series after series: local time, Unix time, instrument, GPIB
//        address, channel, unit, value; plus glitch and raw columns when glitches are included.
//   Excel: a Series sheet (one row per series, with count, first/last time, mean, standard
//        deviation, min, max), then a sheet per series: time as an Excel date-time to the
//        millisecond, seconds since the series' first reading, and the value formatted to
//        the decimals the instrument sent (or in scientific notation for very small values).
//        A series longer than Excel's row limit continues on further sheets.
public static class MeasurementExport
{
    private const int MaxRowsPerSheet = 1_048_575;
    private const int MaxDecimals = 10;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string FileName(string extension) =>
        $"readings-{DateTime.Now:yyyy-MM-dd-HHmm}.{extension}";

    // ------------------------------------------------------------------ CSV

    public static async Task WriteCsvAsync(MeasurementLog log, MeasurementStore store, bool includeGlitches, Stream output)
    {
        log.Flush();
        var sources = log.Sources.ToDictionary(s => s.Source);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false), 1 << 16);
        await writer.WriteLineAsync("Time,Unix time (s),Instrument,Model,Where,Channel,Unit,Value" + (includeGlitches ? ",Glitch,Raw" : ""));
        foreach (var series in log.AllSeries)
        {
            var (name, model, where) = Describe(series, sources);
            var prefix = $"{Csv(name)},{Csv(model)},{Csv(where)},{Csv(series.Channel)},{Csv(series.Unit)},";
            foreach (var p in store.ReadPoints(series.Id, includeGlitches))
            {
                var line = new StringBuilder(96)
                    .Append(LocalTime(p.Time).ToString("yyyy-MM-dd HH:mm:ss.fff", Inv)).Append(',')
                    .Append(p.Time.ToString("0.000", Inv)).Append(',')
                    .Append(prefix)
                    .Append(p.Value is { } v ? v.ToString("R", Inv) : "");
                if (includeGlitches)
                    line.Append(',').Append(p.Glitch ? "yes" : "").Append(',').Append(p.Glitch ? Csv(p.Raw ?? "") : "");
                await writer.WriteLineAsync(line.ToString());
            }
        }
    }

    private static string Csv(string text) =>
        text.IndexOfAny([',', '"', '\n', '\r']) < 0 ? text : $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static DateTime LocalTime(double unix) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unix * 1000)).LocalDateTime;

    // ------------------------------------------------------------------ Excel

    private sealed class SeriesSummary
    {
        public long Count;
        public long Numbers;
        public double First = double.NaN, Last = double.NaN;
        public double Mean, M2;
        public double Min = double.PositiveInfinity, Max = double.NegativeInfinity, MaxAbs;
        public int Decimals;
        public int Significant;
        public long Glitches;

        public double StdDev => Numbers > 1 ? Math.Sqrt(M2 / (Numbers - 1)) : double.NaN;

        public void Add(MeasurementStore.StoredPoint p)
        {
            Count++;
            if (double.IsNaN(First))
                First = p.Time;
            Last = p.Time;
            if (p.Glitch)
                Glitches++;
            if (p.Value is not { } v)
                return;
            // Welford's running mean and variance.
            Numbers++;
            var delta = v - Mean;
            Mean += delta / Numbers;
            M2 += delta * (v - Mean);
            Min = Math.Min(Min, v);
            Max = Math.Max(Max, v);
            MaxAbs = Math.Max(MaxAbs, Math.Abs(v));
            var d = DecimalsOf(v);
            Decimals = Math.Max(Decimals, d);
            if (v != 0)
                Significant = Math.Max(Significant, d + (int)Math.Floor(Math.Log10(Math.Abs(v))) + 1);
        }

        // Fixed decimals, as the instrument sent them, unless the values are tiny (currents in
        // nA, say): then scientific with the significant digits they have.
        public string NumberFormat =>
            MaxAbs is > 0 and < 1e-3
                ? "0." + new string('0', Math.Clamp(Significant - 1, 1, MaxDecimals)) + "E+00"
                : Decimals == 0 ? "0" : "0." + new string('0', Math.Min(Decimals, MaxDecimals));
    }

    // The fewest decimals that give this value back (readings are parsed from decimal text, so
    // this is how many the instrument sent, trailing zeros aside), allowing for floating-point
    // noise in values that were calculated.
    private static int DecimalsOf(double v)
    {
        var tolerance = Math.Abs(v) * 1e-12;
        for (var d = 0; d <= 15; d++)
            if (Math.Abs(Math.Round(v, d) - v) <= tolerance)
                return d;
        return 15;
    }

    public static void WriteXlsx(MeasurementLog log, MeasurementStore store, bool includeGlitches, Stream output)
    {
        log.Flush();
        var sources = log.Sources.ToDictionary(s => s.Source);
        var allSeries = log.AllSeries;

        // First pass: what each series needs (number format, summary).
        var summaries = allSeries.Select(s =>
        {
            var summary = new SeriesSummary();
            foreach (var p in store.ReadPoints(s.Id, includeGlitches))
                summary.Add(p);
            return summary;
        }).ToList();

        // Styles: 0 default, 1 header, 2 date-time, 3 seconds, 4 date-time (s), then one value
        // format per distinct series format.
        var valueFormats = summaries.Select(s => s.NumberFormat).Distinct().ToList();
        const uint HeaderStyle = 1, DateTimeStyle = 2, SecondsStyle = 3, DateStyle = 4, SpreadStyle = 5;
        uint ValueStyle(SeriesSummary s) => 6 + (uint)valueFormats.IndexOf(s.NumberFormat);

        using var doc = SpreadsheetDocument.Create(output, SpreadsheetDocumentType.Workbook);
        var workbookPart = doc.AddWorkbookPart();
        var stylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
        stylesPart.Stylesheet = Stylesheet(valueFormats);

        var sheets = new List<(string Name, string RelId)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Series" };

        // Summary sheet first in the workbook (written first too).
        var summaryPart = workbookPart.AddNewPart<WorksheetPart>();
        sheets.Add(("Series", workbookPart.GetIdOfPart(summaryPart)));
        var sheetNames = allSeries.Select(s => UniqueName(names, SheetName(s, sources))).ToList();
        using (var w = OpenXmlWriter.Create(summaryPart))
        {
            string[] headers = ["Instrument", "Model", "Where", "Channel", "Unit", "Readings", "First", "Last", "Mean", "Std dev", "Min", "Max", "Glitches", "Sheet"];
            StartSheet(w, [24, 18, 26, 16, 8, 11, 23, 23, 16, 14, 16, 16, 10, 22]);
            WriteRow(w, headers.Select(h => Text(h, HeaderStyle)));
            for (var i = 0; i < allSeries.Count; i++)
            {
                var s = allSeries[i];
                var sum = summaries[i];
                var vs = ValueStyle(sum);
                WriteRow(w,
                [
                    Text(Describe(s, sources).Name),
                    Text(Describe(s, sources).Model),
                    Text(Describe(s, sources).Where),
                    Text(s.Channel),
                    Text(s.Unit),
                    Number(sum.Count),
                    double.IsNaN(sum.First) ? Empty() : Number(LocalTime(sum.First).ToOADate(), DateStyle),
                    double.IsNaN(sum.Last) ? Empty() : Number(LocalTime(sum.Last).ToOADate(), DateStyle),
                    sum.Numbers > 0 ? Number(sum.Mean, vs) : Empty(),
                    sum.Numbers > 1 ? Number(sum.StdDev, SpreadStyle) : Empty(),
                    sum.Numbers > 0 ? Number(sum.Min, vs) : Empty(),
                    sum.Numbers > 0 ? Number(sum.Max, vs) : Empty(),
                    includeGlitches ? Number(sum.Glitches) : Text("hidden"),
                    Text(sheetNames[i]),
                ]);
            }
            EndSheet(w);
        }

        // A sheet (or more) per series.
        for (var i = 0; i < allSeries.Count; i++)
        {
            var s = allSeries[i];
            var vs = ValueStyle(summaries[i]);
            var header = string.IsNullOrEmpty(s.Unit) ? s.Channel : $"{s.Channel} ({s.Unit})";
            var first = summaries[i].First;
            OpenXmlWriter? w = null;
            var rows = 0;
            var part = 0;
            try
            {
                foreach (var p in store.ReadPoints(s.Id, includeGlitches))
                {
                    if (w is null || rows == MaxRowsPerSheet)
                    {
                        if (w is not null)
                        {
                            EndSheet(w);
                            w.Dispose();
                        }
                        part++;
                        var sheetPart = workbookPart.AddNewPart<WorksheetPart>();
                        var name = part == 1 ? sheetNames[i] : UniqueName(names, Truncate(sheetNames[i], 26) + $" ({part})");
                        sheets.Add((name, workbookPart.GetIdOfPart(sheetPart)));
                        w = OpenXmlWriter.Create(sheetPart);
                        StartSheet(w, includeGlitches ? [24, 12, 18, 8, 40] : [24, 12, 18]);
                        WriteRow(w, includeGlitches
                            ? [Text("Time", HeaderStyle), Text("Elapsed (s)", HeaderStyle), Text(header, HeaderStyle), Text("Glitch", HeaderStyle), Text("Raw", HeaderStyle)]
                            : [Text("Time", HeaderStyle), Text("Elapsed (s)", HeaderStyle), Text(header, HeaderStyle)]);
                        rows = 0;
                    }
                    var cells = new List<Cell>(5)
                    {
                        Number(LocalTime(p.Time).ToOADate(), DateTimeStyle),
                        Number(Math.Round(p.Time - first, 3), SecondsStyle),
                        p.Value is { } v ? Number(v, vs) : Empty(),
                    };
                    if (includeGlitches && p.Glitch)
                    {
                        cells.Add(Text("yes"));
                        cells.Add(Text(p.Raw ?? ""));
                    }
                    WriteRow(w, cells);
                    rows++;
                }
                if (w is null)
                {
                    // No readings left (e.g. all trimmed): still give the series its sheet.
                    var sheetPart = workbookPart.AddNewPart<WorksheetPart>();
                    sheets.Add((sheetNames[i], workbookPart.GetIdOfPart(sheetPart)));
                    w = OpenXmlWriter.Create(sheetPart);
                    StartSheet(w, [24, 12, 18]);
                    WriteRow(w, [Text("Time", HeaderStyle), Text("Elapsed (s)", HeaderStyle), Text(header, HeaderStyle)]);
                }
                EndSheet(w);
            }
            finally
            {
                w?.Dispose();
            }
        }

        workbookPart.Workbook = new Workbook(new Sheets(sheets.Select((s, i) =>
            new Sheet { Name = s.Name, SheetId = (uint)(i + 1), Id = s.RelId })));
        workbookPart.Workbook.Save();
    }

    // Header row frozen; column widths in characters.
    private static void StartSheet(OpenXmlWriter w, IReadOnlyList<double> widths)
    {
        w.WriteStartElement(new Worksheet());
        w.WriteElement(new SheetViews(new SheetView(
            new Pane { VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen },
            new Selection { Pane = PaneValues.BottomLeft })
        { WorkbookViewId = 0 }));
        w.WriteElement(new Columns(widths.Select((width, i) =>
            new Column { Min = (uint)(i + 1), Max = (uint)(i + 1), Width = width, CustomWidth = true })));
        w.WriteStartElement(new SheetData());
    }

    private static void EndSheet(OpenXmlWriter w)
    {
        w.WriteEndElement(); // sheetData
        w.WriteEndElement(); // worksheet
    }

    private static void WriteRow(OpenXmlWriter w, IEnumerable<Cell> cells)
    {
        w.WriteStartElement(new Row());
        foreach (var cell in cells)
            w.WriteElement(cell);
        w.WriteEndElement();
    }

    private static Cell Number(double value, uint style = 0) =>
        new() { CellValue = new CellValue(value.ToString("R", Inv)), StyleIndex = style == 0 ? null : style };

    private static Cell Text(string text, uint style = 0) =>
        new(new InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(text) { Space = SpaceProcessingModeValues.Preserve }))
        {
            DataType = CellValues.InlineString,
            StyleIndex = style == 0 ? null : style,
        };

    private static Cell Empty() => new();

    private static Stylesheet Stylesheet(IReadOnlyList<string> valueFormats)
    {
        // Custom number formats start at id 164.
        var formats = new List<string> { "yyyy-mm-dd hh:mm:ss.000", "0.000", "yyyy-mm-dd hh:mm:ss", "0.000E+00" };
        formats.AddRange(valueFormats);
        var numberingFormats = new NumberingFormats(formats.Select((f, i) =>
            new NumberingFormat { NumberFormatId = (uint)(164 + i), FormatCode = f }));

        CellFormat Format(uint numFmt, uint font = 0, uint fill = 0) => new()
        {
            NumberFormatId = numFmt,
            FontId = font,
            FillId = fill,
            BorderId = 0,
            FormatId = 0,
            ApplyNumberFormat = numFmt != 0,
            ApplyFont = font != 0,
            ApplyFill = fill != 0,
        };

        var cellFormats = new CellFormats(Format(0), Format(0, 1, 2), Format(164), Format(165), Format(166), Format(167));
        for (var i = 0; i < valueFormats.Count; i++)
            cellFormats.Append(Format((uint)(168 + i)));

        return new Stylesheet(
            numberingFormats,
            new Fonts(
                new Font(new FontSize { Val = 11 }, new FontName { Val = "Calibri" }),
                new Font(new Bold(), new FontSize { Val = 11 }, new FontName { Val = "Calibri" })),
            new Fills(
                new Fill(new PatternFill { PatternType = PatternValues.None }),
                new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFDDE5F0" }) { PatternType = PatternValues.Solid })),
            new Borders(new Border()),
            new CellStyleFormats(new CellFormat()),
            cellFormats);
    }

    // The instrument's name (or for an unnamed one, the instrument it was recorded as), its model
    // (from its name), and where it was last seen.
    private static (string Name, string Model, string Where) Describe(GraphSeries s, Dictionary<string, GraphSource> sources)
    {
        var source = sources.GetValueOrDefault(s.Source);
        var record = SourceKey.InstrumentOf(s.Source) is { } id ? NetGpib.Core.Discovery.InstrumentBook.Current?.Find(id) : null;
        var name = record?.Nickname ?? source?.Name ?? s.Instrument;
        var model = record?.Definition?.DisplayName ?? (record is null ? s.Instrument : record.DefinitionKey);
        return (name, model, NetGpib.Core.Gpib.GpibAddress.Label(source?.Address ?? s.Address));
    }

    // "Ref #2 DC V": the instrument's name and channel; Excel allows 31 characters, none of []:*?/.
    private static string SheetName(GraphSeries s, Dictionary<string, GraphSource> sources)
    {
        var instrument = Describe(s, sources).Name;
        var name = new string($"{instrument} {s.Channel}".Select(c => "[]:*?/\\".Contains(c) ? '-' : c).ToArray()).Trim('\'', ' ');
        return Truncate(name.Length == 0 ? $"{NetGpib.Core.Gpib.GpibAddress.Label(s.Address)}" : name, 31);
    }

    private static string UniqueName(HashSet<string> used, string name)
    {
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++)
            candidate = Truncate(name, 31 - $" ({n})".Length) + $" ({n})";
        return candidate;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd();
}
