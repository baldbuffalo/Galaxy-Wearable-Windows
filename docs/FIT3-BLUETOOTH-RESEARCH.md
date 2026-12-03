# Galaxy Fit3 Bluetooth research notes

## Objective

Understand the Fit3's publicly observable Bluetooth behavior and determine which parts of a companion connection can be implemented on Windows.

## Current status

- [x] Native WinUI 3 app shell and BLE advertisement discovery service added.
- [ ] Test discovery against a real Galaxy Fit3 on Windows.
- [ ] Record advertised local name, address, connectability, signal strength, and manufacturer/service data where available.
- [ ] Inspect GATT services only after a user explicitly selects a device and Windows grants access.
- [ ] Compare findings with public, documented research and open-source implementations.
- [ ] Determine the complete Samsung companion pairing sequence and any companion-specific identity requirements.
- [x] Add an explicit Windows BLE pairing action that creates a separate OS-managed bond; it does not import or clone a phone bond.
- [ ] Verify on a physical Fit3 that a second Windows bond is accepted and the existing phone bond remains usable.
- [x] Save the Windows device identity/address after a successful setup or connection.
- [x] Attempt to reconnect to the saved Windows bond when the app launches.
- [ ] Verify automatic reconnect on the physical Fit3 after closing and reopening the app.
- [ ] Verify the Fit3's disconnected-phone indicator behavior after a Windows SAP session.
- [ ] Implement and verify the remaining Samsung first-run companion initialization without guessing proprietary commands.

## Important distinctions

- Bluetooth visibility does not prove a device is paired.
- A paired Windows Bluetooth device is not automatically a Samsung Galaxy Wearable companion.
- BLE advertisement scanning does not reveal all GATT services; services are generally queried after connecting.
- A service UUID alone does not prove what a proprietary characteristic does.
- No guessed write commands should be sent to the band. Any protocol implementation should be grounded in public documentation or reproducible observations.

## Separate Windows bond versus phone-bond reuse

The Fit3 firmware's BLE peer-record manager uses a five-entry table. It inserts a new peer at the front and, when the table is already full, shifts out the last entry. Therefore a Windows pairing is a separate bond, not a transfer of the existing phone's LTK/IRK; if all five peer slots are occupied, creating another bond can evict the oldest stored peer. The app requires an explicit confirmation before invoking Windows pairing.

Windows pairing uses the documented `DeviceInformation.Pairing.PairAsync(DevicePairingProtectionLevel.EncryptionAndAuthentication)` API. Windows manages the resulting security credentials in its Bluetooth stack. The app does not export, display, or copy the phone's private keys. Successful BLE pairing still does not prove the Samsung companion identity or that every SAP operation is authorized.

**Physical validation required:** the direct Windows setup and saved-bond reconnect path has not yet been tested on the user's Fit3. After resetting the watch, use **Set up on this PC**, complete the Windows pairing prompt, and record whether the SAP capability handshake succeeds. Then close/reopen the app and verify it reconnects without another pairing prompt. Also verify whether the Fit3's disconnected-phone indicator clears and whether the S26 can still pair/reconnect. Windows pairing creates a separate bond; it does not clone the S26's existing LTK/IRK.

## Test log

Add Windows version, Bluetooth adapter, Fit3 firmware version, scan observations, and reproduction steps here. Do not include personal health data or account credentials.
