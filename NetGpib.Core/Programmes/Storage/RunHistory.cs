using System.Globalization;
using System.Text;

namespace NetGpib.Core.Programmes.Storage;

// Brings back the runs saved in the runs folder when the app starts: each run.db is read (its
// readings are left on disk until a page asks for them). Folders from before run.db existed -
// a CSV per phase, events.log and programme.json - are converted to a run.db once, with their
// results worked out again from the readings. The old files are left where they are.
public static class RunHistory
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static List<ProgrammeRun> Load(string runsDirectory, Action<string>? warn = null)
    {
        var runs = new List<ProgrammeRun>();
        if (!Directory.Exists(runsDirectory))
            return runs;

        foreach (var dir in Directory.GetDirectories(runsDirectory))
        {
            try
            {
                var db = Path.Combine(dir, RunDatabase.FileName);
                if (!File.Exists(db) && File.Exists(Path.Combine(dir, "programme.json")))
                    ImportLegacy(dir);
                if (File.Exists(db) && Open(dir) is { } run)
                    runs.Add(run);
            }
            catch (Exception ex)
            {
                warn?.Invoke($"Couldn't load the run in '{dir}': {ex.Message}");
            }
        }
        return runs.OrderByDescending(r => r.StartedAt).ToList();
    }

    private static ProgrammeRun? Open(string dir)
    {
        var path = Path.Combine(dir, RunDatabase.FileName);
        var stored = RunDatabase.Load(path);
        if (stored.State == RunState.Running)
        {
            // Still "running" on disk, but nothing is running it: the app was cut off.
            RunDatabase.MarkInterrupted(path, RunDatabase.LastActivity(path) ?? stored.Started,
                "Interrupted: the app stopped (crash or power cut) while this was running.");
            stored = RunDatabase.Load(path);
        }

        var definition = ProgrammeJson.Deserialize<ProgrammeDefinition>(stored.ProgrammeJson);
        var template = ProgrammeTemplates.Find(stored.TemplateKey);
        if (definition is null || template is null)
            return null;

        var run = new ProgrammeRun(stored.Id, definition, template, dir, stored.Started) { Settings = stored.Settings, Instruments = stored.Instruments };
        foreach (var p in stored.Phases)
        {
            var channels = p.Channels.Select((c, i) => new PhaseChannel(c.Key, c.Label, c.Unit, i)).ToList();
            var phase = new PhaseRecord(p.Index, p.Name, p.TypeKey, p.TypeName, p.Description, channels, p.Started)
            {
                Settings = p.Settings,
                SampleCount = p.Readings,
            };
            foreach (var s in p.Summary)
                phase.SetSummary(s);
            foreach (var t in p.Tables)
                phase.SetTable(t);
            if (p.Outcome != PhaseOutcome.Running)
                phase.End(p.Outcome, p.EndReason, p.Ended);
            run.AddPhase(phase);
        }
        foreach (var e in stored.Events)
            run.AddEvent(e, write: false);
        run.Finish(stored.State, stored.Error, stored.Ended ?? stored.Started);
        return run;
    }

    // ------------------------------------------------------------------ CSV-era runs

    private static void ImportLegacy(string dir)
    {
        var definition = ProgrammeJson.Deserialize<ProgrammeDefinition>(File.ReadAllText(Path.Combine(dir, "programme.json")))
            ?? throw new InvalidDataException("programme.json is empty.");
        var template = ProgrammeTemplates.Find(definition.TemplateKey)
            ?? throw new InvalidDataException($"Unknown programme type '{definition.TemplateKey}'.");
        var events = ReadEventLog(Path.Combine(dir, "events.log"));
        var csvFiles = Directory.GetFiles(dir, "*.csv").OrderBy(f => f, StringComparer.Ordinal).ToList();

        var started = events.Count > 0 ? events[0].Time : new DateTimeOffset(Directory.GetCreationTime(dir));
        var programmeArgs = template.ProgrammeArgs(definition.Settings);
        var run = new ProgrammeRun(Guid.NewGuid(), definition, template, dir, started)
        {
            Settings = LabelledValue.FromSettings(programmeArgs),
        };

        var (state, error) = RunOutcome(events);
        var enabled = definition.Phases.Where(p => p.Enabled).ToList();

        // Built under a temporary name so an import that fails part-way is simply tried again.
        var temp = Path.Combine(dir, RunDatabase.FileName + ".importing");
        File.Delete(temp);
        using (var db = RunDatabase.Create(temp, run))
        {
            run.Database = db;
            foreach (var csv in csvFiles)
            {
                var fileName = Path.GetFileNameWithoutExtension(csv);
                var space = fileName.IndexOf(' ');
                if (space <= 0 || !int.TryParse(fileName[..space], Inv, out var number))
                    continue;
                var index = number - 1;
                var phaseDef = enabled.ElementAtOrDefault(index);
                var type = template.FindPhaseType(phaseDef?.TypeKey);
                if (phaseDef is null || type is null)
                    continue;
                var name = string.IsNullOrWhiteSpace(phaseDef.Name) ? type.DisplayName : phaseDef.Name;
                var phaseArgs = template.PhaseArgs(type, phaseDef.Settings, programmeArgs);

                var (labels, rows) = ReadCsv(csv);
                var channels = labels.Select((label, i) =>
                {
                    var (l, unit) = SplitUnit(label);
                    return new PhaseChannel(phaseDef.Channels.ElementAtOrDefault(i)?.Key ?? $"c{i}", l, unit, i);
                }).ToList();
                var samples = rows.Select(r => new Sample(r.Time, TimeSpan.FromSeconds(r.Elapsed),
                    channels.Select((c, i) => (c.Key, r.Values.ElementAtOrDefault(i))).ToDictionary(x => x.Key, x => x.Item2))).ToList();

                // When the phase began: its "Phase n of m" line, or its first reading.
                var startLine = events.FirstOrDefault(e => e.Message.StartsWith($"Phase {number} of ", StringComparison.Ordinal));
                var description = startLine is not null && startLine.Message.IndexOf(" - ", StringComparison.Ordinal) is var dash and >= 0
                    ? startLine.Message[(dash + 3)..].TrimEnd('.')
                    : type.Summarize(phaseArgs);
                var phaseStart = startLine?.Time ?? (samples.Count > 0 ? samples[0].Time - samples[0].Elapsed : started);

                var record = new PhaseRecord(index, name, type.Key, type.DisplayName, description, channels, phaseStart)
                {
                    Settings = LabelledValue.FromSettings(phaseArgs),
                    SampleCount = samples.Count,
                };
                run.AddPhase(record);
                db.AddSamples(record, rows.Select(r => (r.Time, r.Elapsed, (IReadOnlyList<double?>)r.Values)));
                foreach (var s in type.SummarizeReadings(samples, phaseArgs, programmeArgs))
                    record.SetSummary(s);

                var lastReading = samples.Count > 0 ? samples[^1].Time : phaseStart;
                var finished = events.FirstOrDefault(e => e.Message.StartsWith($"{name} finished: ", StringComparison.Ordinal) && e.Time >= phaseStart);
                var skipped = events.FirstOrDefault(e => e.Message == $"{name} skipped." && e.Time >= phaseStart);
                if (finished is not null)
                    record.End(PhaseOutcome.Completed, finished.Message[$"{name} finished: ".Length..], finished.Time);
                else if (skipped is not null)
                    record.End(PhaseOutcome.Skipped, "Skipped.", skipped.Time);
                else if (state == RunState.Stopped)
                    record.End(PhaseOutcome.Stopped, "Programme stopped.", lastReading);
                else if (state == RunState.Failed)
                    record.End(PhaseOutcome.Failed, error, lastReading);
                else
                    record.End(PhaseOutcome.Completed, null, lastReading);
                db.UpdatePhase(record);
            }

            foreach (var e in events)
            {
                db.AddEvent(e);
                run.AddEvent(e, write: false);
            }
            run.Finish(state, error, events.Count > 0 ? events[^1].Time : started);
            db.Finish(run);
            run.Database = null;
        }
        File.Move(temp, Path.Combine(dir, RunDatabase.FileName));
    }

    private static (RunState, string?) RunOutcome(IReadOnlyList<RunEvent> events)
    {
        foreach (var e in events)
        {
            if (e.Message == "Stopped.")
                return (RunState.Stopped, null);
            foreach (var prefix in new[] { "Aborted: ", "Failed: " })
                if (e.IsError && e.Message.StartsWith(prefix, StringComparison.Ordinal))
                    return (RunState.Failed, e.Message[prefix.Length..]);
        }
        return (RunState.Completed, null);
    }

    // "2026-11-24 23:20:13  [ERROR ]message"
    private static List<RunEvent> ReadEventLog(string path)
    {
        var events = new List<RunEvent>();
        if (!File.Exists(path))
            return events;
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length < 21 || !DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.AssumeLocal, out var time))
                continue;
            var message = line[19..].TrimStart();
            var isError = message.StartsWith("ERROR ", StringComparison.Ordinal);
            events.Add(new RunEvent(new DateTimeOffset(time), isError ? message[6..] : message, isError));
        }
        return events;
    }

    private static (List<string> Labels, List<(DateTimeOffset Time, double Elapsed, double?[] Values)> Rows) ReadCsv(string path)
    {
        var lines = File.ReadAllLines(path);
        var header = SplitCsv(lines.FirstOrDefault() ?? "");
        var labels = header.Skip(2).ToList();
        var rows = new List<(DateTimeOffset, double, double?[])>();
        foreach (var line in lines.Skip(1))
        {
            var cells = SplitCsv(line);
            if (cells.Count < 2 || !DateTime.TryParseExact(cells[0], "yyyy-MM-dd HH:mm:ss.fff", Inv, DateTimeStyles.AssumeLocal, out var time))
                continue;
            var values = new double?[labels.Count];
            for (var i = 0; i < values.Length; i++)
                values[i] = i + 2 < cells.Count && double.TryParse(cells[i + 2], NumberStyles.Float, Inv, out var v) ? v : null;
            rows.Add((new DateTimeOffset(time), double.TryParse(cells[1], NumberStyles.Float, Inv, out var e) ? e : 0, values));
        }
        return (labels, rows);
    }

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString());
        return cells;
    }

    // "Battery voltage (V)" -> ("Battery voltage", "V")
    private static (string Label, string Unit) SplitUnit(string header)
    {
        var open = header.LastIndexOf(" (", StringComparison.Ordinal);
        return open > 0 && header.EndsWith(')') ? (header[..open], header[(open + 2)..^1]) : (header, "");
    }
}
