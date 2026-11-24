using NetGpib.Core.Discovery;
using NetGpib.Core.Gpib;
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

app.Run();
