# NetGpib

A browser-based bench controller for GPIB test equipment. It runs on a Raspberry Pi with a USB–GPIB adapter, and any device on the network can use it through a web browser.

- **Bench:** every instrument on every adapter is found and identified automatically. Each gets a control card with a live display, and the cards can be reordered and saved as named layouts.
- **Named instruments:** each instrument is known by a name you give it (the one on its front-panel label), recognised by its serial number where it reports one, and otherwise by model and GPIB address on any adapter until you confirm it.
- **Several adapters:** Agilent 82357B (linux-gpib), AR488 (Arduino) and Prologix GPIB-ETHERNET adapters side by side, each its own bus, added and removed from the browser.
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

* **DC power supply**
  * Sorensen
    * DLM 20-30
* **DC electronic load**
  * HP / Agilent / Keysight
    * 6060B, 6063B (one driver; it reads which from `*IDN?`), with software constant power
* **DC voltage/current standard**
  * Krohn-Hite / EDC
    * 522 (and with the 1 V option)
* **Multimeter**
  * Fluke
    * 45
  * HP / Agilent / Keysight
    * 3478A, 34401A
  * Keithley / Tektronix
    * 199 (+ 1992 scanner card), 2700 (+ 77xx cards), 2001, 2002
* **SMU / Dynamic Source**
  * Keithley
    * 2420
  * HP / Agilent / Keysight
    * 66332A

Instruments are defined in code (`NetGpib.Core/Instruments/InstrumentRegistry.cs`). Adding one means writing a driver, a catalog entry and a bench card.

### Supported GPIB adapters

* Agilent / Keysight 82357B (USB, through linux-gpib)
* AR488 (Arduino, USB serial; see [AR488 firmware](#ar488-firmware))
* Prologix GPIB-ETHERNET (network; see [Prologix GPIB-ETHERNET](#prologix-gpib-ethernet))


**HP 6060B/6063B constant power.** These loads have CC, CR and CV but no constant-power mode, so the card adds **CP**: NetGpib runs the load in CC and, on every reading, sets the current to the power wanted divided by the measured voltage. It runs on the server (it carries on with the page closed, and keeps readback going) until another mode is chosen. It starts at 0 W, and the card shows only the active mode's settings. It's only as good as the readings are fast (a few a second), so the power drifts with the voltage between corrections. The current never goes above the CP max current, rises by at most half again per reading, and is set to 0 below 0.5 V.

## Layout

- `NetGpib.Core`: GPIB buses (linux-gpib via P/Invoke, AR488 over USB serial), instrument drivers, bus discovery, streaming and programmes.
- `NetGpib.Web`: Blazor Server UI.

## Requirements

- .NET 10
- At least one GPIB adapter:
  - [linux-gpib](https://linux-gpib.sourceforge.io/) with `libgpib.so` installed and the adapter configured in `/etc/gpib.conf` (tested with an Agilent 82357B on a Raspberry Pi 5), and/or
  - an [AR488](https://github.com/larrye11ison/AR488) on a USB serial port (tested on an Arduino Uno and a CH340 clone; see [AR488 firmware](#ar488-firmware)), and/or
  - a [Prologix GPIB-ETHERNET](https://prologix.biz) controller on the network (tested with firmware 01.06.06.00; see [Prologix GPIB-ETHERNET](#prologix-gpib-ethernet)).

The app also starts without GPIB hardware (for example on a development PC); it only reports bus errors once something tries to use the bus.

## GPIB buses

Each GPIB adapter on the Pi drives its own bus. The **Adapters** page lists them with their status, scans one bus at a time, and finds and adds new adapters:

- **Finding adapters** looks for AR488s on serial ports that no bus is using, and only on USB serial chips Arduino boards use. Opening an Arduino's port resets it, so ports in use are never touched. It also lists linux-gpib boards from `/etc/gpib.conf` that no bus uses. Buses already in use, live readings and running programmes aren't affected.
- **An AR488 is best added with a name stored in it** (`++id name`, firmware 0.53 or later). The page can write one when adding the adapter. The bus then finds its adapter on whichever USB socket it's plugged into. This also tells identical boards apart: CH340 clones have no serial number, so two of them share one `/dev/serial/by-id` name. Without a name, the bus is tied to its USB socket (`/dev/serial/by-path/...`).
- **A Prologix GPIB-ETHERNET is added by its host name or IP address** (Add a Prologix GPIB-ETHERNET). The app connects, checks that a Prologix answers and adds it as a bus. It isn't looked for on the network.
- **Renaming a bus** keeps its number. For an AR488 the new name can also be stored in the adapter.
- **Removing a bus** keeps its instruments' saved settings. The adapter gets the same bus number if it's added again.

The buses are kept in `gpib.json` next to `NetGpib.Web.dll`. The Adapters page writes it; it can also be edited by hand while the app is stopped. It isn't part of the build, so deploying doesn't overwrite it. Without the file there's one bus: linux-gpib board `gpib0` as bus 0.

```json
{
  "Gpib": {
    "Buses": [
      { "Id": 0, "Name": "82357B", "Kind": "linux-gpib", "Board": 0 },
      { "Id": 1, "Name": "UTAH", "Kind": "ar488", "IdName": "UTAH" },
      { "Id": 3, "Name": "PRLGX1", "Kind": "prologix", "Host": "prlgx1" }
    ],
    "AdapterIds": { "linux-gpib:0": 0, "ar488:UTAH": 1, "prologix:prlgx1:1234": 3 }
  }
}
```

- **Kinds:**
  - `linux-gpib`: a board from `/etc/gpib.conf`, so several 82357Bs are several boards.
  - `ar488`: an [AR488](https://github.com/larrye11ison/AR488), found by `IdName` or on a fixed `Port`. `Baud` defaults to 115200; the app also tries 500000 (see below). The app sets the adapter up itself: controller mode, `++auto 0`, LF + EOI at the end of every command, and EOT after EOI. It works with firmware 0.51 and 0.53.
  - `prologix`: a Prologix GPIB-ETHERNET at `Host` (a host name or IP address), on `TcpPort` (default 1234).
- **`AdapterIds`** remembers each adapter's bus number, even after its bus is removed.
- **Addresses:** an instrument's address in the app is `Id × 100 + GPIB address`. GPIB 25 on bus 1 is `125`, as in `/instrument/125`. Bus 0 keeps plain 1–30, so data saved with one adapter still applies. Never renumber a bus once its instruments are saved anywhere.
- **Buses run independently:** each has its own lock and SRQ handling. If an adapter is unplugged, only its bus goes offline, and it comes back when the adapter is plugged in again (unless linux-gpib's driver crashed, which needs a reboot). The AR488 and the Prologix can't interrupt the host, so their SRQ line is polled about every 15 ms while anything streams from it.
- **Unplugging an AR488** is safe at any time: a read that hangs on a vanished USB port is abandoned after a few seconds, and the adapter is found again (by name, on any socket) when it comes back.
- **Labels** show the adapter model and name with the GPIB address, e.g. `AR488 · UTAH · GPIB 23` or `Agilent 82357B · GPIB 9`.

### Prologix GPIB-ETHERNET

- **Settings.** The app sets the controller up on every connection, as for the AR488: controller mode, `++auto 0`, LF + EOI at the end of every command, and EOT after EOI. It sends `++savecfg 0` first, so changing address and timeout doesn't wear out the controller's EEPROM. The settings saved in it aren't changed.
- **One connection at a time.** A Prologix serves one TCP connection. While NetGpib has it, other programs (a terminal, NetFinder) usually can't connect; stop the app (or remove the bus) to use one. If one does get in, the controller drops NetGpib's connection, and NetGpib connects again the next time it uses the bus. A connection unused for 10 s is checked before use. A controller that's switched off or off the network shows as offline, and the bus comes back when it answers again.
- **Finding instruments.** The Prologix has no `++fndl`, so a scan serial polls each address with a 50 ms timeout (about 2 s for all 30).
- **Timeouts.** Its read timeout is at most 3 s. For instruments given longer timeouts, the app asks it to read again until the instrument's timeout has passed.

### AR488 firmware

- **Use the [larrye11ison/AR488](https://github.com/larrye11ison/AR488) fork** (0.53 or later). The original [Twilight-Logic/AR488](https://github.com/Twilight-Logic/AR488) is archived, and through 0.55 (including `src-refactored`) it sends the EOT character with `print` instead of `write`, so it arrives as decimal digits (`"10"`) rather than the byte. The fork fixes that in both `src` and `src-refactored`, and its `++ver` says `(EOT fix)`. The app copes with stock firmware too. The adapters here run the fork's `src` tree (0.53.46).
- **500000 baud is worth having.** An ATmega328P at 16 MHz makes 500000 baud exactly, where 115200 is 2.1% off. Build with `AR_SERIAL_SPEED 500000`; the app tries the bus's configured speed first and then the other one, and the Adapters page shows the speed each adapter answered at. Tested on a genuine Uno (16U2 USB chip); CH340 and CP2102 boards should manage it too. Counterfeit PL2303 boards are best avoided.
- **Speed.** The firmware handles one command per pass of its main loop and has a 64-byte receive buffer, so the app keeps no more than 48 bytes ahead of it (syncing with `++ver`) instead of pausing after every command, and reads replies in chunks. On a Keithley 2700, `*IDN?` takes about 40 ms and a serial poll about 4 ms; live readings run at 11/s at 115200 baud and 13/s at 500000, limited by the meter.

## Instruments and their names

Every instrument gets a name: give it the one on its front-panel label. The name is what the bench card, the graph and run records show, and it stays with the instrument when it's moved to another adapter.

- **Instruments that report a serial number** in `*IDN?` (the Keithley 2700, the Sorensen DLM) are recognised by model and serial number wherever they are, and named after it the first time they're seen. They show as **Identified**.
- **The rest** (a 34401A reports serial `0`; the 3478A and 199 have no `*IDN?` at all) are recognised by model and the GPIB address they're expected at, on any adapter. This relies on giving each instrument its own GPIB address. Such a match is only likely, so the card shows **Unconfirmed: probably «name»**, with **Confirm** and **Not this one**. A confirmation lasts, across restarts, until the instrument is no longer found there or its adapter goes offline.
- **Which one?** means more than one instrument of that model is expected at that address; **Unnamed** means none is. Either way you pick one of your instruments of that model, or name a new one.
- **After changing an instrument's GPIB address,** change where NetGpib expects it: pick it from **Not this one** at its new address, or set **Expected at GPIB** in the card's GPIB section, or use the **Instruments** page.

The **Instruments** page lists every named instrument with its model, serial number, expected address and where it is now. Instruments can be renamed, re-pointed or forgotten there even while they're switched off.

Everything follows the name rather than the address:

- **Programmes** choose instruments by name. When one starts, each instrument is looked for where it was last seen, then at its expected GPIB address on every adapter. An instrument that's only Unconfirmed stops the start, with a button to confirm it there and then.
- **Bench cards** keep their place and collapsed state when an instrument moves to another adapter.
- **Recorded readings** are kept per instrument, so the graph continues the same line after a move. The CSV and Excel downloads give each reading's instrument name, model and where it was (adapter and GPIB address).

Programmes, bench layouts and readings saved by address before instruments had names are switched over the first time the app starts (the old `programmes.json` is kept as `programmes.by-address.json`).

The instruments are kept in `instruments.json`. The first time the app starts without it, it's made from the older `instrument-assignments.json` (one instrument per model and GPIB address, named like `34401A @23`), which is left as it was.

## Programme runs

Each run is saved to its own folder under `runs/` as a `run.db` SQLite database: the programme as it ran, settings, phase results, events and every reading. It also records each instrument the run used: its name, model, serial number, how it was identified (serial number, confirmed or unconfirmed), adapter, GPIB address, and the full `*IDN?` reply, which includes the firmware version. The Excel download lists them on its summary sheet.

## Build and deploy

```sh
dotnet publish NetGpib.Web/NetGpib.Web.csproj -c Release -o publish
```

Copy `publish/` to the Pi and run `NetGpib.Web.dll` there, for example as a systemd service with `ASPNETCORE_URLS=http://0.0.0.0:5000`.

The app keeps its state next to itself: `gpib.json` (adapters), `instruments.json` (named instruments), `bench-layout.json`, `programmes.json`, `runs/` and `measurements.db`. These files aren't in the repository, and copying a new `publish/` over an existing install leaves them alone.
