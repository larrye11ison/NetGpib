using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Programmes;

// Commands that belong to the programme rather than an instrument (CommandStep.Instrument null).
public static class ProgrammeCommands
{
    public static InstrumentCatalog Catalog { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "wait",
            Label = "Wait",
            Help = "Pause before the next command, e.g. to let a meter settle after a range change.",
            Parameters =
            [
                new ParameterDefinition { Key = "seconds", Label = "Wait", Unit = "s", Default = "1", Min = 0 },
            ],
            Execute = (_, a, ct) => Task.Delay(TimeSpan.FromSeconds(a.Number("seconds")), ct),
        },
    ], [], includeRawCommand: false);

    public static InstrumentCatalog For(InstrumentRef? instrument) =>
        instrument is null ? Catalog : instrument.Definition?.Catalog ?? InstrumentCatalog.Empty;
}

// Everything that can be checked without the bus. The editor shows these live; the runner
// refuses to start while there are any.
public static class ProgrammeValidator
{
    public static IReadOnlyList<string> Validate(ProgrammeDefinition p)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name))
            problems.Add("Give the programme a name.");

        var template = ProgrammeTemplates.Find(p.TemplateKey);
        if (template is null)
        {
            problems.Add($"Unknown programme type '{p.TemplateKey}'.");
            return problems;
        }

        if (!(p.SampleIntervalSeconds >= 0.2))
            problems.Add("Reading interval: must be at least 0.2 s.");
        if (!(p.FirstReadingDelaySeconds >= 0 && p.FirstReadingDelaySeconds <= 60))
            problems.Add("First reading after: must be between 0 and 60 s.");

        var programmeArgs = template.ProgrammeArgs(p.Settings);
        var programmeProblems = programmeArgs.Validate();
        problems.AddRange(programmeProblems);

        foreach (var role in template.Roles)
        {
            var instrument = p.Roles.GetValueOrDefault(role.Key);
            if (instrument is null)
            {
                if (!role.Optional)
                    problems.Add($"{role.Label}: choose an instrument.");
            }
            else if (!role.Accepts(instrument.Definition))
                problems.Add($"{role.Label}: {instrument.ShortLabel} can't do this.");
        }

        if (!p.Phases.Any(ph => ph.Enabled))
            problems.Add("Add at least one phase (or enable one).");

        for (var i = 0; i < p.Phases.Count; i++)
        {
            var phase = p.Phases[i];
            if (!phase.Enabled)
                continue;
            var where = $"Phase {i + 1} ({(string.IsNullOrWhiteSpace(phase.Name) ? "unnamed" : phase.Name)})";
            var type = template.FindPhaseType(phase.TypeKey);
            if (type is null)
            {
                problems.Add($"{where}: unknown phase type '{phase.TypeKey}'.");
                continue;
            }

            problems.AddRange(template.PhaseArgs(type, phase.Settings, programmeArgs).Validate(reportUnresolvedAuto: programmeProblems.Count == 0).Select(m => $"{where}: {m}"));

            for (var s = 0; s < phase.Setup.Count; s++)
            {
                var step = phase.Setup[s];
                var command = ProgrammeCommands.For(step.Instrument).FindCommand(step.CommandKey);
                if (command is null)
                    problems.Add($"{where}, command {s + 1}: choose a command.");
                else
                    problems.AddRange(command.Arguments(step.Arguments).Validate().Select(m => $"{where}, command {s + 1}: {m}"));
            }

            foreach (var key in type.ChannelKeys)
                if (phase.Channels.All(c => c.Key != key))
                    problems.Add($"{where}: {template.FindChannel(key)?.Label ?? key} isn't measured.");

            foreach (var channel in phase.Channels)
            {
                var label = channel.IsExtra
                    ? (string.IsNullOrWhiteSpace(channel.Label) ? "extra measurement" : channel.Label)
                    : template.FindChannel(channel.Key)?.Label ?? channel.Key;
                if (channel.IsExtra && string.IsNullOrWhiteSpace(channel.Label))
                    problems.Add($"{where}: give the extra measurement a name.");
                // A followed channel without an instrument is its role's problem, reported above.
                if (template.IsFollowed(channel.Key) && channel.Instrument is null)
                    continue;
                if (channel.Instrument is null || channel.Instrument.Definition?.Catalog.FindMeasurement(channel.MeasurementKey) is null)
                    problems.Add($"{where}: {label}: choose an instrument and measurement.");
                if (!double.IsFinite(channel.Scale) || channel.Scale == 0 || !double.IsFinite(channel.Offset))
                    problems.Add($"{where}: {label}: scale must be a non-zero number.");
            }
        }

        foreach (var clash in p.UsedInstruments().GroupBy(i => i.Instrument).Where(g => g.Select(i => i.DefinitionKey).Distinct().Count() > 1))
            problems.Add($"{clash.First().ShortLabel} is used as more than one instrument type ({string.Join(", ", clash.Select(i => i.Definition?.DisplayName ?? i.DefinitionKey))}).");

        return problems;
    }
}
