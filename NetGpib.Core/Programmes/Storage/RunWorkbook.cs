using ClosedXML.Excel;

namespace NetGpib.Core.Programmes.Storage;

// A run as an Excel workbook: a Summary sheet first (parameters, then each phase's results, as
// label/value pairs under section headings), then one sheet of readings per phase, then the
// event log. Built from run.db, so it works the same for a run in progress and an old one.
public static class RunWorkbook
{
    private const string DateFormat = "yyyy-mm-dd hh:mm:ss";
    private const string ReadingTimeFormat = "yyyy-mm-dd hh:mm:ss.000";
    private const string DurationFormat = "[h]:mm:ss";
    private const string ReadingFormat = "0.000000";

    private static readonly XLColor SectionFill = XLColor.FromHtml("#DDE5F0");
    private static readonly XLColor SubsectionFill = XLColor.FromHtml("#F0F3F8");

    public static void Write(string databasePath, Stream output)
    {
        var run = RunDatabase.Load(databasePath);
        using var workbook = new XLWorkbook();
        WriteSummary(workbook.AddWorksheet("Summary"), run);

        var names = new HashSet<string>(["Summary", "Events"], StringComparer.OrdinalIgnoreCase);
        foreach (var phase in run.Phases)
            WritePhase(workbook.AddWorksheet(SheetName($"{phase.Index + 1} {phase.Name}", names)), databasePath, phase);

        WriteEvents(workbook.AddWorksheet("Events"), run);
        workbook.SaveAs(output);
    }

    // ------------------------------------------------------------------ summary

    private static void WriteSummary(IXLWorksheet ws, StoredRun run)
    {
        var row = 1;
        ws.Cell(row, 1).Value = run.Name;
        ws.Cell(row, 1).Style.Font.Bold = true;
        ws.Cell(row, 1).Style.Font.FontSize = 14;
        row += 2;

        Section(ws, ref row, "Parameters", SectionFill);
        Pair(ws, ref row, "Programme", run.Name);
        if (!string.IsNullOrWhiteSpace(run.Description))
            Pair(ws, ref row, "Description", run.Description);
        Pair(ws, ref row, "Programme type", ProgrammeTemplates.Find(run.TemplateKey)?.DisplayName ?? run.TemplateKey);
        Pair(ws, ref row, "Started", run.Started);
        if (run.Ended is { } ended)
        {
            Pair(ws, ref row, "Ended", ended);
            Pair(ws, ref row, "Duration", ended - run.Started);
        }
        Pair(ws, ref row, "Result", run.State.ToString());
        if (run.Error is not null)
            Pair(ws, ref row, "Error", run.Error);
        Pair(ws, ref row, "Reading interval", new LabelledValue("", "", run.SampleIntervalSeconds, "s"));
        Pair(ws, ref row, "First reading after", new LabelledValue("", "", run.FirstReadingDelaySeconds, "s"));
        foreach (var setting in run.Settings)
            Pair(ws, ref row, setting.Label, setting);
        foreach (var phase in run.Phases.Where(p => p.Settings.Count > 0))
        {
            Section(ws, ref row, $"Phase {phase.Index + 1}: {phase.Name} ({phase.TypeName})", SubsectionFill);
            foreach (var setting in phase.Settings)
                Pair(ws, ref row, setting.Label, setting);
        }

        if (run.Instruments.Count > 0)
        {
            row++;
            Section(ws, ref row, "Instruments", SectionFill);
            string[] headers = ["Name", "Model", "Serial number", "Identified by", "Adapter", "GPIB address", "*IDN? reply"];
            for (var c = 0; c < headers.Length; c++)
            {
                ws.Cell(row, c + 1).Value = headers[c];
                ws.Cell(row, c + 1).Style.Font.Bold = true;
                ws.Cell(row, c + 1).Style.Fill.BackgroundColor = SubsectionFill;
            }
            row++;
            foreach (var i in run.Instruments)
            {
                ws.Cell(row, 1).Value = i.Nickname ?? "(unnamed)";
                ws.Cell(row, 2).Value = i.Model;
                ws.Cell(row, 3).Value = i.Serial ?? "";
                ws.Cell(row, 4).Value = i.IdentifiedBy;
                ws.Cell(row, 5).Value = i.Adapter ?? $"bus {i.Bus}";
                ws.Cell(row, 6).Value = i.Pad;
                ws.Cell(row, 7).Value = i.Idn ?? "";
                row++;
            }
        }

        row++;
        Section(ws, ref row, "Results", SectionFill);
        foreach (var phase in run.Phases)
        {
            Section(ws, ref row, $"Phase {phase.Index + 1}: {phase.Name} ({phase.TypeName})", SubsectionFill);
            Pair(ws, ref row, "Outcome", phase.Outcome.ToString());
            if (!string.IsNullOrEmpty(phase.EndReason))
                Pair(ws, ref row, "End reason", phase.EndReason);
            Pair(ws, ref row, "Started", phase.Started);
            if (phase.Ended is { } end)
            {
                Pair(ws, ref row, "Ended", end);
                Pair(ws, ref row, "Duration", end - phase.Started);
            }
            Pair(ws, ref row, "Readings", new LabelledValue("", "", phase.Readings, null));
            foreach (var result in phase.Summary)
                Pair(ws, ref row, result.Label, result, ResultFormat(result.Unit));
            foreach (var table in phase.Tables)
                Table(ws, ref row, table);
        }

        // Wide enough for labels and table cells; long notes spill into the empty cells beside them.
        var lastColumn = Math.Max(run.Instruments.Count > 0 ? 7 : 2, run.Phases.SelectMany(p => p.Tables).Select(t => t.Columns.Count).DefaultIfEmpty(0).Max());
        for (var c = 1; c <= lastColumn; c++)
        {
            ws.Column(c).AdjustToContents();
            ws.Column(c).Width = Math.Min(ws.Column(c).Width, 48);
        }
    }

    private static void Section(IXLWorksheet ws, ref int row, string title, XLColor fill)
    {
        var range = ws.Range(row, 1, row, 2);
        range.Style.Fill.BackgroundColor = fill;
        range.Style.Font.Bold = true;
        ws.Cell(row, 1).Value = title;
        row++;
    }

    private static void Pair(IXLWorksheet ws, ref int row, string label, string value)
    {
        ws.Cell(row, 1).Value = label;
        ws.Cell(row, 2).Value = value;
        row++;
    }

    private static void Pair(IXLWorksheet ws, ref int row, string label, DateTimeOffset value)
    {
        ws.Cell(row, 1).Value = label;
        ws.Cell(row, 2).Value = value.LocalDateTime;
        ws.Cell(row, 2).Style.NumberFormat.Format = DateFormat;
        ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        row++;
    }

    private static void Pair(IXLWorksheet ws, ref int row, string label, TimeSpan value)
    {
        ws.Cell(row, 1).Value = label;
        ws.Cell(row, 2).Value = value;
        ws.Cell(row, 2).Style.NumberFormat.Format = DurationFormat;
        ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        row++;
    }

    // Measured results get fixed decimals; settings (typed in, so already short) show as they are.
    private static string ResultFormat(string? unit) => unit switch
    {
        "Ah" or "Wh" or "V" or "A" or "W" => "0.0000",
        "%" => "0.0",
        _ => "0.####",
    };

    // Numbers stay numbers, with the unit in the cell's format ("0.9823 Ah" that sums as 0.9823).
    private static void Pair(IXLWorksheet ws, ref int row, string label, LabelledValue value, string numberFormat = "General")
    {
        ws.Cell(row, 1).Value = label;
        var cell = ws.Cell(row, 2);
        if (value.Number is { } number && double.IsFinite(number))
        {
            cell.Value = number;
            cell.Style.NumberFormat.Format = string.IsNullOrEmpty(value.Unit)
                ? numberFormat
                : $"{numberFormat}\" {value.Unit.Replace("\"", "")}\"";
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        }
        else
        {
            cell.Value = value.Text;
        }
        row++;
    }

    private static readonly Dictionary<ResultGrade, XLColor> GradeFill = new()
    {
        [ResultGrade.Good] = XLColor.FromHtml("#D5F0DD"),
        [ResultGrade.Fair] = XLColor.FromHtml("#E9F5CF"),
        [ResultGrade.Poor] = XLColor.FromHtml("#FFEBC2"),
        [ResultGrade.Bad] = XLColor.FromHtml("#F9D2D2"),
    };

    // A result table under its title: a header row (with units), then the rows, numbers kept as
    // numbers and graded cells filled in their grade's colour.
    private static void Table(IXLWorksheet ws, ref int row, ResultTable table)
    {
        row++;
        ws.Cell(row, 1).Value = table.Title;
        ws.Cell(row, 1).Style.Font.Bold = true;
        row++;
        for (var c = 0; c < table.Columns.Count; c++)
        {
            var column = table.Columns[c];
            var cell = ws.Cell(row, c + 1);
            cell.Value = string.IsNullOrEmpty(column.Unit) ? column.Header : $"{column.Header} ({column.Unit})";
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = SubsectionFill;
        }
        row++;
        foreach (var cells in table.Rows)
        {
            for (var c = 0; c < cells.Count && c < table.Columns.Count; c++)
            {
                var value = cells[c];
                var cell = ws.Cell(row, c + 1);
                if (value.Number is { } number && double.IsFinite(number))
                {
                    cell.Value = number;
                    cell.Style.NumberFormat.Format = "0.####";
                }
                else
                {
                    cell.Value = value.Text;
                }
                if (GradeFill.TryGetValue(value.Grade, out var fill))
                    cell.Style.Fill.BackgroundColor = fill;
            }
            row++;
        }
        if (!string.IsNullOrWhiteSpace(table.Note))
        {
            ws.Cell(row, 1).Value = table.Note;
            ws.Cell(row, 1).Style.Font.Italic = true;
            row++;
        }
    }

    // ------------------------------------------------------------------ readings

    private static void WritePhase(IXLWorksheet ws, string databasePath, StoredPhase phase)
    {
        ws.Cell(1, 1).Value = "Time";
        ws.Cell(1, 2).Value = "Elapsed (s)";
        for (var i = 0; i < phase.Channels.Count; i++)
        {
            var c = phase.Channels[i];
            ws.Cell(1, i + 3).Value = string.IsNullOrEmpty(c.Unit) ? c.Label : $"{c.Label} ({c.Unit})";
        }

        var row = 2;
        foreach (var (unix, elapsed, values) in RunDatabase.ReadSamples(databasePath, phase))
        {
            ws.Cell(row, 1).Value = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unix * 1000)).LocalDateTime;
            ws.Cell(row, 2).Value = elapsed;
            for (var i = 0; i < values.Length; i++)
                if (values[i] is { } v)
                    ws.Cell(row, i + 3).Value = v;
            row++;
        }

        var lastColumn = phase.Channels.Count + 2;
        ws.Column(1).Style.NumberFormat.Format = ReadingTimeFormat;
        ws.Column(2).Style.NumberFormat.Format = "0.000";
        if (phase.Channels.Count > 0)
            ws.Columns(3, lastColumn).Style.NumberFormat.Format = ReadingFormat;

        var header = ws.Range(1, 1, 1, lastColumn);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = SectionFill;
        ws.SheetView.FreezeRows(1);
        if (row > 2)
            ws.Range(1, 1, row - 1, lastColumn).SetAutoFilter();

        // Every row is formatted alike, so sizing to the first few hundred is enough and keeps
        // long runs (tens of thousands of rows) quick.
        ws.Columns(1, lastColumn).AdjustToContents(1, Math.Min(row - 1, 500));
    }

    private static void WriteEvents(IXLWorksheet ws, StoredRun run)
    {
        ws.Cell(1, 1).Value = "Time";
        ws.Cell(1, 2).Value = "Message";
        var row = 2;
        foreach (var e in run.Events)
        {
            ws.Cell(row, 1).Value = e.Time.LocalDateTime;
            ws.Cell(row, 2).Value = e.IsError ? "ERROR: " + e.Message : e.Message;
            if (e.IsError)
                ws.Cell(row, 2).Style.Font.FontColor = XLColor.DarkRed;
            row++;
        }
        ws.Column(1).Style.NumberFormat.Format = DateFormat;
        var header = ws.Range(1, 1, 1, 2);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = SectionFill;
        ws.SheetView.FreezeRows(1);
        ws.Columns(1, 2).AdjustToContents();
    }

    // Excel: at most 31 characters, none of []:*?/\ , unique ignoring case.
    private static string SheetName(string wanted, HashSet<string> used)
    {
        var clean = new string(wanted.Select(ch => "[]:*?/\\".Contains(ch) ? '_' : ch).ToArray()).Trim().Trim('\'');
        if (clean.Length == 0)
            clean = "Phase";
        var name = clean.Length > 31 ? clean[..31] : clean;
        for (var n = 2; !used.Add(name); n++)
        {
            var suffix = $" ({n})";
            name = (clean.Length > 31 - suffix.Length ? clean[..(31 - suffix.Length)] : clean) + suffix;
        }
        return name;
    }
}
