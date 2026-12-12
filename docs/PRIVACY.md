# Privacy

Elevated runs cache their native library in the protected `OneClickHotspot\native` directory under Program Files. You can remove this cache with administrator rights after exiting.

One Click Hotspot has no account, telemetry, advertising or upload feature. It uses Windows to share your connection. A health check asks the hotspot gateway to resolve Microsoft's connectivity-test hostname.

Windows stores the hotspot credentials. Choose **Show** to see the password or **Show QR code** to generate a code for the saved network. Anyone who scans the code can join. Both are hidden by default and hide together after 30 seconds, when you leave the window or when the saved credentials change. The app discards the QR image when it hides it. Windows also supplies device names and addresses for the connected-device list.

Connection preferences and metered-network consent live in `HKCU\Software\OneClickHotspot`. Enabling startup adds an entry to your Windows sign-in settings. The local log and extracted native library cache live under `%LOCALAPPDATA%\OneClickHotspot` during ordinary use.

The app saves a support ZIP only when you choose to export one. It includes only recognized events from the current and previous logs and removes startup details from those entries. It redacts the current hotspot name, password and device addresses from the exported log and diagnostics. If it cannot read both the current network name and password, it omits logs and diagnostic details. It skips oversized, inaccessible or redirected log files. You choose where to save the ZIP and whether to share it. Review it before sharing.

To remove local data, disable startup, exit the app, and delete its EXE, preferences, local data folder and any support ZIPs you saved. Deleting the EXE does not undo hotspot, service or adapter changes already made in Windows.
