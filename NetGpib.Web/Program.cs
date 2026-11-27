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

// One physical GPIB adapter -> singletons. GpibTransport initializes lazily on first real
// use, so this is safe to register even when running off the Pi (e.g. UI layout iteration).
builder.Services.AddSingleton<GpibTransport>();
builder.Services.AddSingleton(_ => new InstrumentAssignmentStore(
    Path.Combine(builder.Environment.ContentRootPath, "instrument-assignments.json")));
builder.Services.AddSingleton<GpibBusScanner>();
builder.Services.AddSingleton<InstrumentConfirmationTracker>();
// Per browser session (circuit): the readings the graph shows.
builder.Services.AddScoped<NetGpib.Web.Components.Graph.MeasurementLog>();
builder.Services.AddSingleton(_ => new BenchLayoutStore(
    Path.Combine(builder.Environment.ContentRootPath, "bench-layout.json")));
builder.Services.AddSingleton(_ => new ProgrammeStore(
    Path.Combine(builder.Environment.ContentRootPath, "programmes.json")));
// One reading stream per instrument, shared by every browser session and any running programme.
builder.Services.AddSingleton<InstrumentStreams>();
// Runs live here, not in a browser session, so a test carries on with the page closed.
builder.Services.AddSingleton(sp => ProgrammeRunner.ForBus(
    sp.GetRequiredService<GpibTransport>(), sp.GetRequiredService<GpibBusScanner>(), sp.GetRequiredService<InstrumentStreams>(),
    Path.Combine(builder.Environment.ContentRootPath, "runs")));

var app = builder.Build();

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

// Don't leave a battery on charge because the service was restarted: stop any running
// programme (which turns outputs off) before the GPIB transport is torn down. Then put any
// instrument that's streaming readings back in its normal trigger mode.
app.Lifetime.ApplicationStopping.Register(() =>
{
    app.Services.GetRequiredService<ProgrammeRunner>().StopAndWait(TimeSpan.FromSeconds(20));
    app.Services.GetRequiredService<InstrumentStreams>().StopAll(TimeSpan.FromSeconds(5));
});

app.Run();
