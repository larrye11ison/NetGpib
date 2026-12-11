# NetGpib

A browser-based bench controller for GPIB test equipment. It runs on a Raspberry Pi with a USB–GPIB adapter, and any device on the network can use it through a web browser.

- **Bench:** every instrument on the bus is found and identified automatically. Each gets a control card with a live display, and the cards can be reordered and saved as named layouts.
- **Live readings:** instruments push readings with service requests (SRQ), so several instruments can stream at once without tying up the bus.
- **Graph:** readings from any instrument, kept on disk, with CSV and Excel export.
- **Programmes:** automated tests (battery charge/discharge, voltage standard checks, meter-against-reference comparison) that run on the server and keep going with the browser closed.

![Bench with an Agilent 66332A and a Keithley 2420 streaming readings](docs/images/bench.png)

## Screenshots

**Graph.** Tick instruments to plot their readings and pick a time window. Drag across the plot to zoom in, and download the readings as CSV or Excel.

![Graph of the 66332A's voltage and current while its setpoint is stepped](docs/images/graph.png)

**Programmes.** Start a new test from a template, or edit, duplicate and rerun a saved one.

![Programmes page with the test templates and saved programmes](docs/images/programmes.png)

**Programme runs.** Each run records every phase with its own results and chart. Runs can be downloaded as Excel or as a SQLite database.

![Discharge phase of a completed battery test](docs/images/battery-run.png)

## Supported instruments

| Instrument | Kind |
|---|---|
| Agilent 34401A | Multimeter |
| Agilent 66332A | DC power supply |
| Fluke 45 | Dual-display multimeter |
| HP 3478A | Multimeter |
| Keithley 199 (+ 1992 scanner) | Multimeter |
| Keithley 2001 / 2002 | Multimeters |
| Keithley 2700 (+ 77xx cards) | Multimeter / data acquisition |
| Keithley 2420 | SourceMeter (SMU) |
| Krohn-Hite / EDC 522 | DC voltage/current standard |

Instruments are defined in code (`NetGpib.Core/Instruments/InstrumentRegistry.cs`). Adding one means writing a driver, a catalog entry and a bench card.

## Layout

- `NetGpib.Core`: GPIB transport (linux-gpib via P/Invoke), instrument drivers, bus discovery, streaming and programmes.
- `NetGpib.Web`: Blazor Server UI.

## Requirements

- .NET 10
- [linux-gpib](https://linux-gpib.sourceforge.io/) with `libgpib.so` installed and the adapter configured as `gpib0` in `/etc/gpib.conf`. All testing thus far used an Agilent 82357B on a Raspberry Pi 5.

The app also starts without GPIB hardware (for example on a development PC); it only reports bus errors once something tries to use the bus.

## Build and deploy

```sh
dotnet publish NetGpib.Web/NetGpib.Web.csproj -c Release -o publish
```

Copy `publish/` to the Pi and run `NetGpib.Web.dll` there, for example as a systemd service with `ASPNETCORE_URLS=http://0.0.0.0:5000`.

The app keeps its state next to itself: instrument assignments, bench layouts, programmes, programme runs and the measurements database. These files aren't in the repository, and copying a new `publish/` over an existing install leaves them alone.
