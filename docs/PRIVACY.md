# Privacy

Elevated runs cache their native library in the protected `OneClickHotspot\native` directory under Program Files. You can remove this cache with administrator rights after exiting.

One Click Hotspot has no account, telemetry, advertising or upload feature. It uses Windows to share your connection. A health check asks the hotspot gateway to resolve Microsoft's connectivity-test hostname.

Windows stores the hotspot credentials. The app reads them to display the password when you choose **Show** and to draw the Wi-Fi QR code. Anyone who scans the code can use it to join. Windows also supplies device names and addresses for the connected-device list.

Connection preferences and metered-network consent live in `HKCU\Software\OneClickHotspot`. Enabling startup adds an entry to your Windows sign-in settings. The local log and extracted native library cache live under `%LOCALAPPDATA%\OneClickHotspot` during ordinary use.

The app saves a support ZIP only when you choose to export one. It redacts the current hotspot name, password and device addresses from the exported log and diagnostics. If it cannot read both the current network name and password, it omits logs and diagnostic details. It skips oversized, inaccessible or redirected log files. You choose where to save the ZIP and whether to share it. Review it before sharing, especially if you have older logs.

To remove local data, disable startup, exit the app, and delete its EXE, preferences, local data folder and any support ZIPs you saved. Deleting the EXE does not undo hotspot, service or adapter changes already made in Windows.
