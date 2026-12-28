# EDPlotter

EDPlotter is a Windows companion app for Elite Dangerous. It reads the game journal, builds system and carrier routes, copies the next destination, automates optional jump actions, and converts Elite screenshot BMP files to PNG.

## Features

- Build Boxel Survey lists and skip systems already present in your journal or EDSM.
- Plot neutron routes with Spansh, using standard neutron boosts or Caspian overcharge.
- Plan trade routes with Spansh and track purchase and sale progress.
- Plan fleet carrier routes and view carrier jump and cooldown information.
- Save, reopen, and export route lists.
- Configure the keyboard keys used for automatic honking and opening the galaxy map.
- Watch a screenshot folder and convert BMP screenshots to PNG.
- Keep route progress, settings, and window placement between launches.

## Requirements

- Windows 10 or Windows 11, 64-bit.
- Elite Dangerous for journal-based features, automatic jump actions, and game-linked information.
- Internet access for Spansh route and system lookup, EDSM checks, and trade route calculations.
- To build from source, install the .NET 8 SDK with Windows desktop development support.

EDPlotter does not require any other Elite Dangerous companion app. The repository contains the source and data needed to build it, and the published Windows x64 build includes its .NET runtime.

The published Windows x64 build is self-contained and does not require a separate .NET runtime installation.

## Install and start

1. Download and extract the complete published EDPlotter folder.
2. Keep `EDPlotter.exe` beside its included data folders and other published files.
3. Run `EDPlotter.exe`.
4. If the journal or screenshot folders are different from the defaults, set them on the **Screenshot Converter** tab.

EDPlotter stores user settings and route workspace data under `%APPDATA%\EDPlotter`. It does not need administrator access.

## Portable version

The `EDPlotter-Portable` folder can be copied to another folder, USB drive, or Windows PC and launched without installing EDPlotter. Keep the entire folder together, including `portable.mode`, `EDPlotter.exe`, and the published data folders.

When `portable.mode` is present, EDPlotter stores settings, route workspace state, and saved data in the `UserData` folder beside the executable instead of `%APPDATA%\EDPlotter`. Copy or move the whole folder to take that data with you. Journal and screenshot folder settings are still absolute Windows paths, so update them on another PC if its paths differ.

## Tabs

### Boxel Survey

Enter a boxel prefix such as `Phrooe Byoe KX-A d1-`, then set **Start** and **Max count**. Generate checks the requested numbered systems and creates the survey list. The maximum supported search count is 256 systems per generation.

- **Skip systems found in journals** omits systems in the locally read journal history.
- **Skip systems already in EDSM** checks the candidate names with EDSM and omits known matches. This needs internet access.
- **Use Current** takes the current journal system and sets the prefix and start index from it.
- **Add D** adds the D suffix to the prefix, resets Start to 0, and generates that search.
- **Next Sector** advances the sector code before the mass code and generates the search. For example, `AA-A` advances to `BA-A`, then `CA-A`.
- **Open** and **Save** load or save EDPlotter survey files. **Export XLSX** writes the current list to an Excel workbook.

Use the route controls above the grid to start following the survey, copy the next target, move back, mark a target done, select a row as the next target, or clear the list. Arriving in a target system can advance the active route when that system is read from the journal.

### Neutron Router

Enter a source and destination system, jump range, and route efficiency. Choose **Standard neutron x4** or **Caspian overcharge x6**, then select **Plot Route**. EDPlotter submits the request to Spansh and loads the returned route.

Use **Use Current** to fill the source with the current journal system. Open and Save use EDPlotter route files; **Export XLSX** exports the displayed route and its progress fields. Route controls let you start the route, copy the next system, move back, mark a target done, use a selected row, or clear the route.

### Trade Plotter

Set the origin system and station, starting capital, maximum hop distance, hop count, arrival distance, and market age. Cargo capacity can sync from the latest Elite `Loadout` journal event. Adjust the pad and access filters as needed, then choose **Calculate Route**.

The results show each stop, commodity amounts and prices, leg profit, cumulative profit, and purchase/sale progress. **Update Market** refreshes the available market information. **Export XLSX** exports hop and commodity details; **Download JSON** saves the Spansh route response. **Clear Route** clears the current plan.

### Fleet Carrier

Choose the carrier EDPlotter should track, then enter or use the current carrier system as the route source and enter a destination. **Plot Route** requests a carrier route. The tab also shows carrier details, jump and cooldown timers, manifest information, and jump history when those records are available in the journal.

Open accepts EDPlotter carrier course files, JSON, CSV, and XLSX course lists. Save writes an EDPlotter course file. **Export XLSX** exports the current target list. **Copy Discord Brief** copies a formatted carrier brief; the Cargo Manifest and Jump Log buttons open their detail views.

### Surface Mining

The tab reads the current system, body, latitude, and longitude from Elite Dangerous journal and status data. Land on a body, enter a name, and choose **Save Current Location** to add the named point to the list. Saved locations persist with EDPlotter settings, including in portable mode. EDSCAN target details are optional and are not required to save locations.

The **Reset Exo** button in the status bar clears the current estimated exobiology earnings tally. New organic scans after the reset are counted; journal history from before the reset is ignored when EDPlotter rebuilds its totals.

### Automation

After a new FSD jump, EDPlotter can focus Elite Dangerous and send configured keyboard input:

1. Wait 4 seconds after arrival.
2. If Auto Honk is enabled, hold the Honk key for 6.5 seconds.
3. If Auto Map is enabled, press the Map key after the honk step.

Click a **Honk key** or **Map key** field and press the single key bound in Elite Dangerous. The default keys are C and M. Key choices and enabled states are saved automatically. EDPlotter must be able to find and focus the Elite Dangerous game window for input to work.

### Screenshot Converter

The converter watches the configured input folder for BMP screenshots, waits for Elite to finish writing each file, converts it to PNG, names it using the configured format, and removes the source BMP after a successful conversion. The default name format is `%s %Y-%m-%d %H-%M-%S`, where `%s` is the current journal system. Other supported tokens are `%y`, `%m`, `%d`, `%H`, `%M`, and `%S`.

Use **Browse** to set the journal, screenshot input, and output folders. **Restart Watcher** applies folder changes. **Convert Existing** converts BMP files already in the input folder. **Save Settings** saves the current settings.

## Saving and exports

EDPlotter keeps application preferences in `%APPDATA%\EDPlotter\settings.json`, route workspace state in `%APPDATA%\EDPlotter\workspace.json`, and saved mining locations in `%APPDATA%\EDPlotter\surface-mining-locations.json`. This includes automation settings, screenshot folders, route progress, saved surface coordinates, and window position and size.

The route tabs can export XLSX files for use in Excel or other spreadsheet software:

| Tab | Export contents |
| --- | --- |
| Boxel Survey | Target number, completion state, system, and note |
| Neutron Router | Target, completion, distance, remaining distance, estimated jumps, and note |
| Trade Plotter | Hop progress, systems and stations, distance, commodity, amount, prices, and profit |
| Fleet Carrier | Target, completion, distance, fuel, and note |

Carrier course import also accepts spreadsheets with a system column. EDPlotter recognizes headers such as `System`, `System Name`, `Star System`, `Waypoint`, `Destination`, and `Name`.

## Build from source

Open PowerShell in this folder. Build the Windows desktop app with:

```powershell
dotnet build EDPlotter.sln -c Release
```

To create a self-contained single-file Windows x64 publish:

```powershell
dotnet publish src\EDPlotter\EDPlotter.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=false `
  -o .\publish\EDPlotter
```

Run `publish\EDPlotter\EDPlotter.exe` and keep the full published folder together. All source files and data needed by the EDPlotter project are in this repository; no other ED app installation is needed to build or run it.

For a portable publish, use `-o .\publish\EDPlotter-Portable` and create an empty `portable.mode` file in that output folder after publishing:

```powershell
New-Item -ItemType File -Path .\publish\EDPlotter-Portable\portable.mode
```

The app creates `UserData` the first time it starts in portable mode.

## Troubleshooting

- **Journal data does not update:** Confirm Elite Dangerous is writing journals to the folder selected on the Screenshot Converter tab. The default is `%USERPROFILE%\Saved Games\Frontier Developments\Elite Dangerous`.
- **Spansh or EDSM lookup fails:** Check internet access and try again later if the service is unavailable. Local journal-based route progress still works with loaded route data.
- **Auto Honk or Auto Map does not fire:** Check that the selected key matches the in-game bind, that the corresponding option is enabled, and that Elite Dangerous is running and can receive keyboard input.
- **Screenshot conversion does not start:** Confirm the input folder exists and contains BMP files. Check the status shown on the Screenshot Converter tab.
- **A saved window position is off-screen:** EDPlotter checks the virtual desktop at launch and centers the window when the saved bounds are no longer visible.

## Network and local data

Elite journal files are read locally from the configured journal folder. Spansh receives system and route requests when you use its lookup or plotting features. EDSM receives candidate system names when you enable its Boxel skip check. EDPlotter does not ask for Spansh or EDSM credentials.
