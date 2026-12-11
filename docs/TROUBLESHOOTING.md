# Troubleshooting One Click Hotspot

If the hotspot won't turn on, or devices join it but get no internet, choose **Diagnose...**
in the One Click Hotspot window, or right-click the One Click Hotspot icon in the taskbar
and choose **Diagnose...**. It checks each way the hotspot can fail and marks each check
**OK**, **Problem**, **Warning**, **Not checked** (it needs something else first) or
**Can't check** (Windows didn't answer, or has no supported way to tell).

Under a problem, a button fixes it with one click where Windows allows it. A button with a
shield asks for administrator permission first, and if you decline, nothing changes. Each
section below also gives the steps by hand. The sections have the names, and the order,
that Diagnose uses.

## The checks

### Wi-Fi adapter

- *Can't find a Wi-Fi adapter:* a hotspot needs one. Plug in your USB Wi-Fi adapter, or
  look under Network adapters in Device Manager.
- *Turned off in Device Manager:* **Turn on the Wi-Fi adapter**. By hand: in Device
  Manager, right-click the adapter under Network adapters and choose Enable device.
- *Isn't working (with a Windows error code):* **Restart the Wi-Fi adapter**. By hand:
  disable the adapter in Device Manager, then enable it. If the problem comes back, update
  its driver from Windows Update's optional updates, or from the PC or adapter maker.

### Wi-Fi

- *Wi-Fi is off,* or *Airplane mode is on:* **Turn on Wi-Fi**. By hand: use the network
  icon in the taskbar.
- *Windows doesn't let One Click Hotspot see or switch Wi-Fi:* **Open Radios settings**
  and let apps control radios, or turn on Wi-Fi from the network icon in the taskbar.
- *No Wi-Fi to switch on:* see Wi-Fi adapter.

### Mobile Hotspot service

- *Disabled:* **Turn the service back on**. By hand: open Services (`services.msc`),
  double-click Windows Mobile Hotspot Service, set Startup type to Manual, choose OK.
- *Isn't part of this copy of Windows:* some trimmed-down copies of Windows leave it out.
  Repair Windows with an in-place upgrade from Microsoft's Windows download page, which
  keeps your apps and files.

### Internet Connection Sharing service

- *Disabled:* **Turn the service back on**. By hand: in Services, set Internet
  Connection Sharing (ICS) to Startup type Manual.
- *Isn't part of this copy of Windows:* see Mobile Hotspot service.

### WLAN AutoConfig service

- *Disabled,* or *isn't running:* **Turn the service back on** or **Start the service**.
  By hand: in Services, set WLAN AutoConfig to Startup type Automatic, then choose Start.
- *Isn't part of this copy of Windows:* see Mobile Hotspot service.

### Internet sharing driver

- *Stuck:* this usually follows a reset of the Wi-Fi driver. Devices can join but get no
  internet until Windows restarts. Save your work, then **Restart the PC**. By hand, use
  Restart: Shut down doesn't clear it while Fast Startup is on.

### Internet connection

- *Isn't connected to the internet:* connect to Wi-Fi or plug in a network cable. Turning
  the hotspot on waits up to 2 minutes for a connection.
- *Connected but has no internet access:* if the network has a sign-in page, as in hotels
  and airports, sign in from a browser; otherwise connect to another network.

### Connection shared

- *A VPN or virtual adapter (Warning):* devices on the hotspot may join but get no
  internet. A button such as **Share Ethernet instead** shares a physical connection.
  Otherwise choose one under Connection to share in the main window, or disconnect the VPN
  while you use the hotspot. Whether a VPN passes the hotspot's traffic can't be checked.

### Hotspot power saving

- *Turns the hotspot off after 5 minutes with no devices (Warning):* **Keep the hotspot
  on**. By hand: tick Keep hotspot on with no devices in the main window.
- *Windows didn't say (Can't check):* turn off Power saving in Settings > Network &
  internet > Mobile hotspot.

### Wi-Fi adapter power saving

- *May turn the Wi-Fi adapter off to save power (Warning),* or *didn't say (Can't
  check):* **Stop Windows turning it off**; Wi-Fi drops for a few seconds while the adapter
  restarts. By hand: in Device Manager, open the adapter's Properties and, on the Power
  Management tab, clear "Allow the computer to turn off this device to save power".

### Wi-Fi band

- *Set to a band this Wi-Fi adapter can't use:* **Use any band**, or choose another under
  Band in the main window.
- *This PC is on a Wi-Fi network in another band (Warning):* many adapters use only one
  band at a time. **Use any band**.
- *Windows won't say which band (Can't check):* Windows hides it while location access is
  off. If the hotspot won't start, **Use any band**.
- Whether your devices support 5 or 6 GHz can't be checked. If one can't see the hotspot,
  choose 2.4 GHz.

### Network name and password

- *The network name must be 1 to 32 bytes long:* shorten it in the main window. Accented
  letters, other alphabets and emoji take 2 to 4 bytes each.
- *The password must be 8 to 63 characters:* use only English letters, digits, spaces and
  the symbols on a US keyboard.
- *Security this Wi-Fi adapter doesn't support:* **Use WPA2**, or choose WPA2 under
  Security in the main window.
- Whether a device supports WPA3 can't be checked. If an older one can't join a WPA3
  hotspot, use WPA2.

### Sharing allowed

Diagnose explains these without a fix button, because only their owners can change them.
- *Device management* or *a Group Policy:* ask your IT department or an administrator of
  the PC.
- *Your mobile carrier doesn't allow sharing:* ask the carrier, or install its app if it
  needs one.
- *This edition of Windows doesn't include the mobile hotspot:* the Home and Pro editions
  of Windows 10 and 11 include it.
- *The Wi-Fi adapter or its driver can't run a hotspot:* a newer driver may add it; see
  Wi-Fi adapter.

### Address range

- *Uses the same addresses as the hotspot:* the hotspot gives devices 192.168.137.x
  addresses unless changed, and a network this PC is on uses them too. Change the address
  range on that network's router, for example to 192.168.1.x, or connect this PC to
  another network.

### Addresses and name lookups

- *Not checked:* turn the hotspot on, then choose Check again.
- *Devices can't look up websites (DNS):* security software or a firewall rule is blocking
  it, and Diagnose names any it finds. In its settings, allow Internet Connection Sharing,
  or DNS on port 53, for the hotspot network.
- *A device hasn't been given an address (Warning):* if that lasts, allow DHCP on ports 67
  and 68 the same way. A DHCP block can't be checked directly; Diagnose infers it.

### Connected devices

- *The hotspot is full:* Windows lets 8 devices join. Disconnect one to make room.

### Data costs

- *Metered or cellular (Warning):* devices on the hotspot use your data allowance, and
  roaming can cost more. The app asks before sharing such a connection. If it isn't really
  metered, turn off Metered connection in its properties in Settings > Network & internet.

### After a restart

The hotspot belongs to the signed-in user, so Windows can't start it before sign-in. With
start at sign-in on, it turns on once you sign in.
- *Start at sign-in is off:* **Start at sign-in**, or tick it in the main window or the
  tray menu.
- *Turned off in Task Manager or Settings:* tick Start at sign-in again in the app,
  or turn on One Click Hotspot in Windows' Startup apps settings.
- *Moved the EXE:* tick Start at sign-in again to save its new location. Keep the EXE
  in that location while startup is enabled.
- *Windows won't let the app change the startup setting:* on a managed PC, ask your
  IT department. Otherwise, check the app's message for the registry error.

### Mobile hotspot settings page

- *Stays blank or won't open:* fix the Wi-Fi adapter and service problems above first.
- *Can't check:* whether the page opens can't be checked from the app. **Open the page**
  shows it; by hand, it's Settings > Network & internet > Mobile hotspot.

### Permissions

- The app runs without administrator rights. Fixes marked with a shield ask Windows
  first; on a standard account, an administrator types their password into the prompt.

## Still stuck?

In Diagnose, choose **Export support bundle...** to save a zip for troubleshooting. It
holds the app and Windows versions, Diagnose's results and the log, with the network name,
password, and MAC and IP addresses removed. **View log** shows the log itself.
