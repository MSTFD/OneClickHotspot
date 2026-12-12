# Troubleshooting One Click Hotspot

If the hotspot won't turn on, or devices join it but get no internet, choose **Diagnose...**
in the One Click Hotspot window, or right-click the One Click Hotspot icon in the taskbar
and choose **Diagnose...**. It checks each way the hotspot can fail and marks each check
**OK**, **Problem**, **Warning**, **Not checked** (it needs something else first) or
**Can't check** (Windows didn't answer, or has no supported way to tell).

Use the button under a problem, or choose **Fix all** at the bottom to review all
current problems and warnings together. Check the list before applying it. It can
include turning on start at sign-in, changing the network or security settings and
disconnecting devices. Cancel leaves everything unchanged. Fix all skips uncertain
checks and is disabled when there is nothing to fix.

Repairs with a shield share one administrator prompt. If you decline that prompt,
other fixes still run. Diagnose handles the adapter, Wi-Fi, services and driver
before hotspot settings. It opens relevant pages for steps you must finish yourself,
then checks again and shows the result under each item. If Windows shows only the
last Settings page, use the individual buttons to revisit the others.

## The checks

### Wi-Fi adapter

- *Can't find a Wi-Fi adapter:* a hotspot needs one. Plug in your USB Wi-Fi adapter,
  or choose **Open Device Manager** and look under Network adapters.
- *Turned off in Device Manager:* **Turn on the Wi-Fi adapter**. By hand: in Device
  Manager, right-click the adapter under Network adapters and choose Enable device.
- *Isn't working (with a Windows error code):* **Restart the Wi-Fi adapter**. By hand:
  disable the adapter in Device Manager, then enable it. If the problem comes back, update
  its driver from Windows Update's optional updates, or from the PC or adapter maker.

### Wi-Fi

- *Wi-Fi is off,* sometimes with *Airplane mode may be on:* **Turn on Wi-Fi**. The fix
  waits up to 5 seconds for Windows to say Wi-Fi is on. If it stays off, turn off
  airplane mode or the PC's Wi-Fi switch, or use the network icon in the taskbar.
- *Windows doesn't let One Click Hotspot see or switch Wi-Fi:* **Open Radios settings**
  and let apps control radios, or turn on Wi-Fi from the network icon in the taskbar.
- *No Wi-Fi to switch on:* **Open Device Manager** and check the adapter as above.

### Mobile Hotspot service

- *Disabled:* **Turn the service back on**. By hand: open Services (`services.msc`),
  double-click Windows Mobile Hotspot Service, set Startup type to Manual, choose OK.
- *Isn't part of this copy of Windows:* **Open Recovery settings** to review Windows
  repair options. A missing service or driver needs Windows repair. The app cannot
  reinstall it. Back up your files before repairing Windows.

### Internet Connection Sharing service

- *Disabled:* **Turn the service back on**. By hand: in Services, set Internet
  Connection Sharing (ICS) to Startup type Manual.
- *Isn't part of this copy of Windows:* see Mobile Hotspot service.

### WLAN AutoConfig service

- *Disabled,* or *isn't running:* **Turn the service back on** or **Start the service**.
  By hand: in Services, set WLAN AutoConfig to Startup type Automatic, then choose Start.
- *Isn't part of this copy of Windows:* see Mobile Hotspot service.

### Internet sharing driver

- *Stopped after an earlier error (OK):* after a Wi-Fi driver reset, Windows may stop
  the ipnat driver with error 31. It usually starts again with the hotspot, so this
  alone isn't a problem.
- *Stopped after an error, and then the hotspot didn't start or turned itself off:*
  choose **Restart the internet sharing driver**. This stops the Mobile Hotspot and
  Internet Connection Sharing services, restarts the ipnat driver and starts both
  services again. Devices may disconnect. Diagnose checks that ipnat is running
  without error 31 and tests hotspot startup. A hotspot that was off is turned off
  after the test. If the driver or the test fails, Diagnose offers **Restart the PC**.
  You can opt into that fallback in the repair summary. It is off by default and runs
  last.
- *Stuck until the PC restarts:* Windows logged that ipnat failed to unload since it
  started, or restarting the driver couldn't start it. Event Viewer shows the failure
  as Kernel-PnP event 1080 under Applications and Services Logs, Microsoft, Windows,
  Kernel-PnP, Device Management. The driver's old copy stays in memory, so restarting
  the driver, services or adapter can't help. One Click Hotspot stops turning the
  hotspot back on and says why. Save your work and choose **Restart the PC**; in
  **Fix all** it runs last. Use Restart because Shut down can leave the driver stuck
  when Fast Startup is on.
- *Missing:* **Open Recovery settings** to review Windows repair options.

### Internet connection

- *Isn't connected to the internet:* **Open network settings** to connect to Wi-Fi or
  plug in a network cable. Turning the hotspot on waits up to 2 minutes for a connection.
  At sign-in, or after Windows turned the hotspot off, it keeps waiting after that and
  turns on when a connection with internet comes.
- *Connected but has no internet access:* if the network has a sign-in page, as in hotels
  and airports, sign in from a browser; otherwise connect to another network.

### Connection shared

- *A VPN or virtual adapter (Warning):* devices on the hotspot may join but get no
  internet. A button such as **Share Ethernet instead** shares a physical connection.
  Otherwise choose one under Connection to share in the main window, or **Open VPN
  settings** to disconnect the VPN. Only you can decide whether to disconnect it.
- While the hotspot is on, the app checks which connection to share when the network
  changes and every 30 seconds, and restarts the hotspot on a new one. When Windows
  says, Diagnose names the connection the running hotspot shares.

### Hotspot power saving

- *Turns the hotspot off after 5 minutes with no devices (Warning):* **Keep the hotspot
  on**. By hand: tick Keep hotspot on with no devices in the main window.
- *Windows didn't say (Can't check):* **Open Mobile hotspot settings** to review
  Power saving.

### Wi-Fi adapter power saving

- *May turn the Wi-Fi adapter off to save power (Warning),* or *didn't say (Can't
  check):* **Stop Windows turning it off**; Wi-Fi drops for a few seconds while the adapter
  restarts. By hand: in Device Manager, open the adapter's Properties and, on the Power
  Management tab, clear "Allow the computer to turn off this device to save power".
- *Set never to turn it off, but the driver didn't confirm it (Can't check):* the
  setting is already made; Windows couldn't ask the driver. If Wi-Fi still drops, update
  the driver.
- *The driver doesn't offer Windows' setting (Can't check):* the driver handles its own
  power saving. Check the adapter maker's settings or a newer driver.

### Wi-Fi band

- *Windows says On, but your phone can't find the hotspot:* scanning a QR code
  supplies the credentials. Your phone still needs to see the Wi-Fi signal.
  Choose **Use 2.4 GHz** in Diagnose when available, or set **Band** to **2.4 GHz**
  in the main window and save. A running hotspot restarts briefly. Refresh the
  phone's Wi-Fi list and reconnect. The band stays selected until changed. To
  undo it, select **Any band** and save. **Fix all** skips this optional action.

- *Set to a band this Wi-Fi adapter can't use:* **Use any band**, or choose another under
  Band in the main window.
- *Set to 6 GHz with WPA2 or WPA3/WPA2 security:* 6 GHz needs WPA3, so the hotspot won't
  start. **Use any band**, or choose WPA3 under Security. The app won't save 6 GHz
  without WPA3.
- *This PC is on a Wi-Fi network in another band (Warning):* many adapters use only one
  band at a time. **Use any band**.
- *Windows won't say which band (Can't check):* Windows hides it while location access is
  off. If the hotspot won't start, **Use any band**.

### Network name and password

- *The network name must be 1 to 32 bytes long:* choose **Edit the network in Settings**
  or shorten it in the main window. Accented letters and emoji take 2 to 4 bytes each.
- *The password must be 8 to 63 characters:* **Edit the network in Settings**. Use
  English letters, digits, spaces and the symbols on a US keyboard.
- *Security this Wi-Fi adapter doesn't support:* **Use WPA2**, or choose WPA2 under
  Security in the main window. On 6 GHz, Use WPA2 also sets any band.
- Whether a device supports WPA3 can't be checked. If an older one can't join a WPA3
  hotspot, use WPA2.

### Sharing allowed

These buttons show where to check restrictions. Only their owners can change them.

- *Device management* or *a Group Policy:* **Open work or school settings** and ask
  your IT department or an administrator of the PC.
- *Your mobile carrier doesn't allow sharing:* **Open cellular settings** and check
  the plan with your carrier. Some plans need the carrier's app.
- *This edition of Windows doesn't include the mobile hotspot:* **Check the Windows
  edition** before contacting support.
- *The Wi-Fi adapter or its driver can't run a hotspot:* **Check optional driver
  updates**. A newer driver may add support.
- *Other restrictions:* **Open network settings** and try a different connection.

### Address range

- *The hotspot's own gateway:* Windows can label the hotspot as another copy of
  your Wi-Fi adapter. When sharing is on, the app checks whether Windows Internet
  Connection Sharing serves DHCP on that gateway. This is normal. Leave the router
  settings alone if no other connection overlaps it.

- *Uses the same addresses as the hotspot:* the hotspot gives devices 192.168.137.x
  addresses unless changed, and a connection that's up on this PC uses them too. Every
  connection is checked, including VPNs and virtual switches. Change the address
  range on that network's router, for example to 192.168.1.x, or **Choose another
  network**.

### Addresses and name lookups

- *Not checked:* turn the hotspot on, then choose Check again.
- *Devices can't look up websites (DNS):* **Open firewall settings** or check the
  security software named in Diagnose. Review Internet Connection Sharing and DNS
  on port 53 for the hotspot network. The app leaves firewall rules unchanged.
- *A device hasn't been given an address (Warning):* if that lasts, allow DHCP on ports 67
  and 68 the same way. A DHCP block can't be checked directly; Diagnose infers it.
- *Windows counts more devices than it listed (Can't check):* choose Check again in a
  moment.

### Connected devices

- *The hotspot is full:* **See connected devices**, then disconnect one on the
  device itself. Windows sets the limit.
- *Windows didn't say how many devices are connected (Can't check):* choose Check again.

### Data costs

- *Metered or cellular (Warning):* devices on the hotspot use your data allowance, and
  roaming can cost more. **Review connection settings** and check your plan. A repair
  that needs to start the hotspot includes data charges in its confirmation. That
  approval applies only to the connection shown during this repair.
- Turning the hotspot on asks before sharing a metered connection, or one whose cost
  Windows doesn't say, once for each network. It asks every time while roaming or over
  the data limit, or when Windows doesn't identify the network.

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

- *Stays blank or won't open:* **Fix all** tries the adapter, service and driver
  repairs first, then opens the page. **Open the page** also works on its own. If the
  PC is set to restart at the end, Fix all doesn't open the page.
- *Can't check:* whether the page opens can't be checked from the app. **Open the page**
  shows it; by hand, it's Settings > Network & internet > Mobile hotspot.

### Permissions

- The app runs without administrator rights. Fixes marked with a shield ask Windows
  first; on a standard account, an administrator types their password into the prompt.

## Still stuck?

In Diagnose, choose **Export support bundle...** to save a zip for troubleshooting. It
holds the app and Windows versions, Diagnose's results and the log, with network names
(now and when Diagnose ran), the password, and MAC and IP addresses removed. **View
log** shows the log itself.
