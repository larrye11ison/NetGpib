using NetGpib.Core.Discovery;
using NetGpib.Core.Gpib;
using NetGpib.Core.Programmes;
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
// Runs live here, not in a browser session, so a test carries on with the page closed.
builder.Services.AddSingleton(sp => ProgrammeRunner.ForBus(
    sp.GetRequiredService<GpibTransport>(), sp.GetRequiredService<GpibBusScanner>(),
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

// A phase's readings as CSV (the file the run is writing, so it works mid-phase too).
app.MapGet("/runs/{id:guid}/phase/{index:int}", (Guid id, int index, ProgrammeRunner runner) =>
{
    var run = runner.Find(id);
    var phase = run?.Phases.ElementAtOrDefault(index);
    if (run is null || phase is null)
        return Results.NotFound();
    var path = Path.Combine(run.Directory, phase.CsvFileName);
    return File.Exists(path) ? Results.File(path, "text/csv", phase.CsvFileName) : Results.NotFound();
});

// Don't leave a battery on charge because the service was restarted: stop any running
// programme (which turns outputs off) before the GPIB transport is torn down.
app.Lifetime.ApplicationStopping.Register(() =>
    app.Services.GetRequiredService<ProgrammeRunner>().StopAndWait(TimeSpan.FromSeconds(20)));

app.Run();
