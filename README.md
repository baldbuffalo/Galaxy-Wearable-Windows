# Galaxy Wearable for Windows

A native Windows companion app aiming to support Samsung Galaxy smartwatches and fitness bands across product generations. The Galaxy Fit3 is the first physical test device, not the app's only target.

> **Status:** Early research build. This project is not affiliated with or endorsed by Samsung. BLE discovery/connection does not mean a watch has completed Samsung's proprietary companion-pairing protocol.

## Design goals

- Model-independent discovery and BLE connection, without maintaining a hardcoded list of watch models.
- Shared GATT inspection and standard Bluetooth feature support where devices expose compatible services.
- Pluggable capability/protocol handlers for device families that require different behavior.
- Clear separation between standard BLE functionality and Samsung-specific authenticated companion features.

## Current features

- Scan for likely Samsung wearables using advertised names, Samsung manufacturer data, and standard watch metadata.
- Discover nearby wearables and offer an explicit **Set up on this PC** action for a reset/unpaired device.
- Create a separate Windows-managed Bluetooth bond through the standard Windows pairing flow; Windows, not the app, retains the bond credentials.
- Save the selected Windows device identity and last-seen BLE address locally, then attempt to reopen that same Windows bond automatically when the app launches again.
- Keep ordinary BLE connection separate from first-time pairing: selecting an already-configured wearable for inspection does not automatically pair, unpair, or reset it.
- Negotiate the documented Fit3 SAP capability handshake on service `1A1A` and issue a read-only WatchInfo request when the band initiates the exchange.
- Enumerate exposed GATT services and characteristics and display their UUIDs/properties.
- Attempt to turn on the Windows Bluetooth radio before scanning, subject to Windows permissions and hardware support.

## Important limitations

The app's reset/unpaired-device path now supports a direct Windows Bluetooth pairing attempt, followed by the documented Fit3 SAP capability handshake. On later app launches, it attempts to reconnect using the Windows device identity and bond already stored by Windows. The app stores the device identity/address, **not raw LTK/IRK keys**.

This is not yet a complete Samsung phone-companion implementation. A successful Windows BLE bond or SAP transport handshake does not prove that the Fit3 has accepted the PC as its Samsung phone companion. The app does not extract the existing S26 bond from the watch, clone the phone's keys, or send an unverified `NEW_PHONE` / first-run initialization command. The Fit3 disconnected-phone indicator may therefore remain visible until the remaining Samsung companion setup and status behavior are understood and verified.

Fit3 Health packets can be requested and decoded into step intervals for protocol research. They are **not yet written to Samsung Health**. Non-empty Fit3 step batches are deliberately left unacknowledged until a genuine Samsung Health destination confirms persistence, so the app does not report data as saved when it is not.

The Windows app now inspects the user's existing Ubuntu WSL Android runtime for the installed Samsung Health package. It checks ADB-connected Android devices first and then the Waydroid shell when available, and reports Samsung Health's package version and exposed component information. This inspection does not use the Samsung Health SDK, Health Connect, or a separate bridge APK. It is groundwork for reproducing the actual Samsung wearable-to-Health handoff: no direct record-write entry point has been verified yet, so non-empty Fit3 batches remain unacknowledged until Samsung Health confirms persistence.

The existing-phone path must remain non-destructive: connecting for inspection does not unpair or reset the watch, and a failed connection is not treated as proof that the watch is reset. Reusing the phone's existing bond from the watch remains a research question; the watch's possession of bond material does not establish that stock firmware exposes it to a Windows app.

**Physical Fit3 testing is required.** In particular, verify that Windows pairing succeeds after a factory reset, that SAP responds, that the PC reconnects after closing/reopening the app, and that the original phone can still reconnect. Pairing creates a separate Windows bond and may consume one of the Fit3's limited peer slots.

## Requirements

- Windows 10 version 2004 (build 19041) or later; Windows 11 recommended.
- Visual Studio 2022 with the **WinUI application development** workload and Windows App SDK support
- Bluetooth LE-capable hardware for live discovery and connection

## Running in the background

Closing the main window hides Galaxy Wearable to the Windows notification area instead of terminating the process. The tray icon can reopen the window or explicitly exit the app. While the app remains running, its Bluetooth service and Windows GATT session stay alive; the service requests `GattSession.MaintainConnection` when Windows reports that capability for the Fit3.

## Build

Open `GalaxyWearable.Windows.sln` in Visual Studio, restore NuGet packages, select the `x64` configuration, and run the `GalaxyWearable.Windows` project. Bluetooth discovery requires Bluetooth to be enabled in Windows. The GitHub Actions workflow publishes a self-contained x64 executable to each successful `build-*` release; ARM64 is listed as a project RID but is not currently published by CI.

## Project layout

- `GalaxyWearable.Windows/` — WinUI 3 app and UI
- `GalaxyWearable.Windows/Models/` — device models
- `GalaxyWearable.Windows/Services/` — shared BLE discovery and connection/GATT services
- `docs/fit3-protocol-notes.md` — initial Fit3 test-device research and limitations

## References

- [Fit3Free: public Galaxy Fit3 BLE/GATT observations](https://github.com/Astroisback/Fit3Free) — third-party reverse-engineering research, not an official Samsung specification.
- [Fit3Bridge protocol reference](https://github.com/GokulArumugam/Fit3Bridge/blob/main/docs/PROTOCOL.md) — public SAP framing and capability-handshake notes; consulted as a protocol reference, not copied source code.
- [Samsung Gulf: pairing the Galaxy Fit3 with a phone](https://www.samsung.com/ae/support/mobile-devices/pairing-your-galaxy-fit3-with-your-phone/).

## License

MIT — see [LICENSE](LICENSE).
