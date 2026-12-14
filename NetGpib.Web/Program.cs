using NetGpib.Core.Discovery;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;
using NetGpib.Core.Programmes;
using NetGpib.Core.Programmes.Storage;
using NetGpib.Web.Components;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// The GPIB buses (adapters) on the Pi, kept in gpib.json beside the app: written by the
// Adapters page, and not part of the build, so deploying doesn't overwrite it. Without it,
// just the 82357B as bus 0. Each bus connects lazily on first real use, so this is safe to
// register even when running off the Pi (e.g. UI layout iteration).
var gpibConfig = new GpibConfigStore(Path.Combine(builder.Environment.ContentRootPath, "gpib.json"));
builder.Services.AddSingleton(gpibConfig);
builder.Services.AddSingleton(_ => new GpibTransport(gpibConfig.Buses));
builder.Services.AddSingleton<AdapterDiscovery>();
// The instruments, by the nicknames they were given (instruments.json; made the first time from
// the older instrument-assignments.json, which is left as it was).
builder.Services.AddSingleton(_ => new InstrumentBook(
    Path.Combine(builder.Environment.ContentRootPath, "instruments.json"),
    Path.Combine(builder.Environment.ContentRootPath, "instrument-assignments.json")));
builder.Services.AddSingleton<GpibBusScanner>();
// Every reading recorded, shared by all browser sessions and kept on disk across restarts;
// each session has its own view of it (what the graph shows).
// Readings recorded by address before instruments had names go to the named instrument of that
// GPIB address (and model, by the name they were recorded under).
builder.Services.AddSingleton(sp => new NetGpib.Web.Components.Graph.MeasurementStore(
    Path.Combine(builder.Environment.ContentRootPath, "measurements.db"),
    (address, name) => NetGpib.Web.Components.Graph.SourceKey.ForLegacy(sp.GetRequiredService<InstrumentBook>(), address, name)));
builder.Services.AddSingleton(sp => new NetGpib.Web.Components.Graph.MeasurementLog(
    sp.GetRequiredService<NetGpib.Web.Components.Graph.MeasurementStore>()));
builder.Services.AddScoped<NetGpib.Web.Components.Graph.GraphView>();
builder.Services.AddSingleton(_ => new BenchLayoutStore(
    Path.Combine(builder.Environment.ContentRootPath, "bench-layout.json")));
// Programmes refer to the named instruments (ones saved by address are switched over on load).
builder.Services.AddSingleton(sp => new ProgrammeStore(
    Path.Combine(builder.Environment.ContentRootPath, "programmes.json"), sp.GetRequiredService<InstrumentBook>()));
// One reading stream per instrument, shared by every browser session and any running programme.
builder.Services.AddSingleton<InstrumentStreams>();
// Software constant power for electronic loads without it (the 6060B), kept running here.
builder.Services.AddSingleton<NetGpib.Core.Instruments.ConstantPowerRegulators>();
// Runs live here, not in a browser session, so a test carries on with the page closed.
builder.Services.AddSingleton(sp => ProgrammeRunner.ForBus(
    sp.GetRequiredService<GpibTransport>(), sp.GetRequiredService<GpibBusScanner>(), sp.GetRequiredService<InstrumentStreams>(),
    Path.Combine(builder.Environment.ContentRootPath, "runs")));

var app = builder.Build();

// Created now so it follows adapters going offline from the start (see GpibBusScanner).
app.Services.GetRequiredService<GpibBusScanner>();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// A run's data: its SQLite database (a consistent copy, so it works mid-run too) or an Excel
// workbook with a summary sheet and a sheet of readings per phase.
app.MapGet("/runs/{id:guid}/download/sqlite", async (Guid id, ProgrammeRunner runner) =>
{
    if (runner.Find(id) is not { } run || !File.Exists(run.DatabasePath))
        return Results.NotFound();
    var copy = Path.Combine(Path.GetTempPath(), $"netgpib-{Guid.NewGuid():N}.db");
    await Task.Run(() => RunDatabase.Backup(run.DatabasePath, copy));
    var stream = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
    return Results.File(stream, "application/vnd.sqlite3", run.DownloadName + ".db");
});
app.MapGet("/runs/{id:guid}/download/xlsx", async (Guid id, ProgrammeRunner runner) =>
{
    if (runner.Find(id) is not { } run || !File.Exists(run.DatabasePath))
        return Results.NotFound();
    var bytes = await Task.Run(() =>
    {
        using var ms = new MemoryStream();
        RunWorkbook.Write(run.DatabasePath, ms);
        return ms.ToArray();
    });
    return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", run.DownloadName + ".xlsx");
});

// The recorded readings (everything kept, not just what the graph shows). glitches=include
// adds readings marked as glitches, with a column saying which; otherwise they're left out.
app.MapGet("/graph/download/csv", (string? glitches, NetGpib.Web.Components.Graph.MeasurementLog log, NetGpib.Web.Components.Graph.MeasurementStore store) =>
    Results.Stream(stream => NetGpib.Web.Components.Graph.MeasurementExport.WriteCsvAsync(log, store, glitches == "include", stream),
        "text/csv; charset=utf-8", NetGpib.Web.Components.Graph.MeasurementExport.FileName("csv")));
app.MapGet("/graph/download/xlsx", async (string? glitches, NetGpib.Web.Components.Graph.MeasurementLog log, NetGpib.Web.Components.Graph.MeasurementStore store) =>
{
    // Built in a temporary file: the workbook format needs a seekable stream.
    var path = Path.Combine(Path.GetTempPath(), $"netgpib-{Guid.NewGuid():N}.xlsx");
    await Task.Run(() =>
    {
        using var file = File.Create(path);
        NetGpib.Web.Components.Graph.MeasurementExport.WriteXlsx(log, store, glitches == "include", file);
    });
    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
    return Results.File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        NetGpib.Web.Components.Graph.MeasurementExport.FileName("xlsx"));
});

// Don't leave a battery on charge because the service was restarted: stop any running
// programme (which turns outputs off) before the GPIB transport is torn down. Then put any
// instrument that's streaming readings back in its normal trigger mode.
app.Lifetime.ApplicationStopping.Register(() =>
{
    app.Services.GetRequiredService<ProgrammeRunner>().StopAndWait(TimeSpan.FromSeconds(20));
    app.Services.GetRequiredService<InstrumentStreams>().StopAll(TimeSpan.FromSeconds(5));
    // The last second of readings.
    app.Services.GetRequiredService<NetGpib.Web.Components.Graph.MeasurementLog>().Flush();
});

app.Run();
