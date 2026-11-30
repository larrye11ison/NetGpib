using NetGpib.Core.Instruments.Catalog;
using NetGpib.Core.Programmes;

namespace NetGpib.Web.Components.Programmes;

public static class StartOptionsHelper
{
    // Programme settings to offer again each time the programme is started.
    public static IReadOnlyList<ParameterDefinition> Asked(ProgrammeTemplate? template) =>
        template?.Settings.Where(s => s.AskAtStart).ToList() ?? [];
}
