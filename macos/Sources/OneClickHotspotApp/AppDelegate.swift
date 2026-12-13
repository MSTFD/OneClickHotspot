import AppKit
import Foundation
import OneClickHotspotCore
import ServiceManagement
import UserNotifications

private final class LockedReplyBox: @unchecked Sendable {
    private let lock = NSLock()
    private var _reply: UInt8 = LocalCommandProtocol.replyFailed

    var reply: UInt8 {
        get { lock.withLock { _reply } }
        set { lock.withLock { _reply = newValue } }
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private let startInMenuBarOnly: Bool
    private let platform: SystemMacPlatform
    private let controller: MacHotspotController
    private let clipboard = PrivacyClipboard()

    private var statusItem: NSStatusItem?
    private let statusHeaderItem = NSMenuItem(title: "Status: Checking...", action: nil, keyEquivalent: "")
    private let toggleMenuItem = NSMenuItem(title: "Turn On", action: #selector(menuToggleClicked), keyEquivalent: "")
    private let copyPasswordItem = NSMenuItem(title: "Copy Password", action: #selector(menuCopyPasswordClicked), keyEquivalent: "")
    private let showWindowItem = NSMenuItem(title: "Show Window", action: #selector(menuShowWindowClicked), keyEquivalent: "")
    private let launchAtLoginItem = NSMenuItem(title: "Launch at Login", action: #selector(menuLaunchAtLoginClicked), keyEquivalent: "")
    private let diagnoseMenuItem = NSMenuItem(title: "Diagnose...", action: #selector(menuDiagnoseClicked), keyEquivalent: "")
    private let quitMenuItem = NSMenuItem(title: "Quit One Click Hotspot", action: #selector(menuQuitClicked), keyEquivalent: "q")

    private var mainWindowController: MainWindowController?
    private var diagnoseWindowController: DiagnoseWindowController?
    private var commandSocket: LocalCommandSocket?
    private var pollTimer: Timer?
    private var workspaceObservers: [NSObjectProtocol] = []

    init(startInMenuBarOnly: Bool) {
        self.startInMenuBarOnly = startInMenuBarOnly
        self.platform = SystemMacPlatform()
        self.controller = MacHotspotController(platform: platform)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        platform.log("Started One Click Hotspot version \(SharingConstants.appVersion) on \(platform.osDescription).")

        setupStatusItem()
        setupControllerCallbacks()
        setupSleepWakeObservers()
        startIpcServerIfAllowed()
        requestNotificationPermissionIfBundled()

        platform.startMonitoringNetworkChanges { [weak self] in
            Task { @MainActor in
                await self?.controller.poll()
                self?.mainWindowController?.refreshUplinks()
                self?.refreshMenusAndWindows()
            }
        }

        pollTimer = Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { [weak self] _ in
            Task { @MainActor in
                await self?.controller.poll()
                self?.refreshMenusAndWindows()
            }
        }

        if !startInMenuBarOnly {
            showMainWindow()
        }

        Task {
            await controller.poll()
            refreshMenusAndWindows()
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        pollTimer?.invalidate()
        pollTimer = nil
        clipboard.clearIfOwned()
        mainWindowController?.hideSecrets()
        commandSocket?.stop()
        platform.stopMonitoringNetworkChanges()
        let wsCenter = NSWorkspace.shared.notificationCenter
        for obs in workspaceObservers {
            wsCenter.removeObserver(obs)
        }
        workspaceObservers.removeAll()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMainWindow()
        return true
    }

    private func setupStatusItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem = item
        updateStatusIcon(for: .checking)

        let menu = NSMenu()
        statusHeaderItem.isEnabled = false
        menu.addItem(statusHeaderItem)
        menu.addItem(.separator())

        for m in [toggleMenuItem, copyPasswordItem, showWindowItem, launchAtLoginItem, diagnoseMenuItem, quitMenuItem] {
            m.target = self
        }

        menu.addItem(toggleMenuItem)
        menu.addItem(copyPasswordItem)
        menu.addItem(showWindowItem)
        menu.addItem(.separator())
        menu.addItem(launchAtLoginItem)
        menu.addItem(diagnoseMenuItem)
        menu.addItem(.separator())
        menu.addItem(quitMenuItem)
        item.menu = menu
        refreshLaunchAtLoginMenuState()
    }

    private func setupControllerCallbacks() {
        controller.onChanged = { [weak self] in
            Task { @MainActor in
                self?.refreshMenusAndWindows()
            }
        }
        controller.confirmMetered = { [weak self] prompt in
            await MainActor.run {
                self?.showMainWindow()
                let alert = NSAlert()
                alert.messageText = "Metered / Low Data Mode Connection"
                alert.informativeText = prompt
                alert.alertStyle = .warning
                alert.addButton(withTitle: "Turn On Anyway")
                alert.addButton(withTitle: "Cancel")
                return alert.runModal() == .alertFirstButtonReturn
            }
        }
        controller.onNewDevicesJoined = { [weak self] count in
            Task { @MainActor in
                self?.postCountOnlyDeviceAlert(count: count)
            }
        }
    }

    private func setupSleepWakeObservers() {
        let wsCenter = NSWorkspace.shared.notificationCenter
        let sleepObs = wsCenter.addObserver(
            forName: NSWorkspace.willSleepNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.mainWindowController?.hideSecrets()
                self?.clipboard.clearIfOwned()
                self?.controller.willSleep()
            }
        }
        let wakeObs = wsCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.controller.didWake()
                await self?.controller.poll()
            }
        }
        workspaceObservers = [sleepObs, wakeObs]
    }

    private func startIpcServerIfAllowed() {
        guard !platform.isRoot else { return }
        do {
            commandSocket = try LocalCommandSocket.start { [weak self] cmd in
                guard let self else { return LocalCommandProtocol.replyFailed }
                if cmd == LocalCommandProtocol.cmdShow {
                    DispatchQueue.main.async { [weak self] in
                        self?.showMainWindow()
                    }
                    return LocalCommandProtocol.replyOk
                }
                let sem = DispatchSemaphore(value: 0)
                let box = LockedReplyBox()
                Task { @MainActor in
                    box.reply = await self.controller.runHeadlessCommand(cmd)
                    self.refreshMenusAndWindows()
                    sem.signal()
                }
                _ = sem.wait(timeout: .now() + .seconds(30))
                return box.reply
            }
        } catch {
            // Another instance may own the socket; continue running UI normally.
        }
    }

    private func requestNotificationPermissionIfBundled() {
        guard Bundle.main.bundleURL.pathExtension == "app" else { return }
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in }
    }

    /// Count-only alert: NEVER includes MAC addresses, IP addresses, or client hostnames.
    private func postCountOnlyDeviceAlert(count: Int) {
        guard count > 0, Bundle.main.bundleURL.pathExtension == "app" else { return }
        let content = UNMutableNotificationContent()
        content.title = "One Click Hotspot"
        content.body = count == 1
            ? "1 new device joined your hotspot."
            : "\(count) new devices joined your hotspot."
        let request = UNNotificationRequest(
            identifier: "io.github.slowcooker648.OneClickHotspot.join.\(UUID().uuidString)",
            content: content,
            trigger: nil
        )
        UNUserNotificationCenter.current().add(request)
    }

    private func updateStatusIcon(for status: HotspotStatus) {
        guard let button = statusItem?.button else { return }
        let symbolName: String
        let description: String
        switch status {
        case .on:
            symbolName = "wifi"
            description = "One Click Hotspot: On"
        case .error:
            symbolName = "exclamationmark.triangle"
            description = "One Click Hotspot: Problem"
        case .off, .starting, .stopping, .checking:
            symbolName = "wifi.slash"
            description = "One Click Hotspot: Off"
        }
        if let image = NSImage(systemSymbolName: symbolName, accessibilityDescription: description) {
            image.isTemplate = true
            button.image = image
            button.title = ""
        } else {
            button.title = status == .on ? "AP" : "AP·"
        }
        button.toolTip = "\(description) (\(controller.clients.count)/\(controller.maxClients))"
    }

    private func refreshMenusAndWindows() {
        updateStatusIcon(for: controller.status)
        statusHeaderItem.title = "Status: \(controller.status.rawValue) (\(controller.clients.count)/\(controller.maxClients))"
        toggleMenuItem.title = controller.status == .on ? "Turn Off" : "Turn On"
        toggleMenuItem.isEnabled = !controller.busy
        refreshLaunchAtLoginMenuState()
        mainWindowController?.refreshState()
    }

    private func refreshLaunchAtLoginMenuState() {
        if Bundle.main.bundleURL.pathExtension == "app" {
            launchAtLoginItem.state = (SMAppService.mainApp.status == .enabled) ? .on : .off
            launchAtLoginItem.isEnabled = true
        } else {
            launchAtLoginItem.state = .off
            launchAtLoginItem.isEnabled = false
        }
    }

    private func setLaunchAtLogin(_ enabled: Bool) {
        guard Bundle.main.bundleURL.pathExtension == "app" else { return }
        do {
            if enabled {
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
        } catch {
            platform.log("Launch at login update failed.")
        }
        refreshLaunchAtLoginMenuState()
        mainWindowController?.refreshLaunchAtLoginState()
    }

    private func showMainWindow() {
        if mainWindowController == nil {
            mainWindowController = MainWindowController(
                platform: platform,
                controller: controller,
                clipboard: clipboard,
                onOpenDiagnose: { [weak self] in self?.showDiagnoseWindow() },
                onLaunchAtLoginChanged: { [weak self] enabled in self?.setLaunchAtLogin(enabled) }
            )
        }
        mainWindowController?.refreshUplinks()
        mainWindowController?.refreshState()
        mainWindowController?.showWindow(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func showDiagnoseWindow() {
        if diagnoseWindowController == nil {
            diagnoseWindowController = DiagnoseWindowController(
                platform: platform,
                controller: controller
            )
        } else {
            diagnoseWindowController?.runChecks()
        }
        diagnoseWindowController?.showWindow(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    // MARK: - Menu Actions

    @objc private func menuToggleClicked() {
        Task {
            await controller.toggle()
            refreshMenusAndWindows()
        }
    }

    /// Copies the saved Wi-Fi password privately without opening the window or revealing the secret.
    @objc private func menuCopyPasswordClicked() {
        let ap = platform.readAccessPointConfig()
        guard !ap.passphrase.isEmpty else { return }
        clipboard.copySecret(ap.passphrase)
    }

    @objc private func menuShowWindowClicked() {
        showMainWindow()
    }

    @objc private func menuLaunchAtLoginClicked() {
        setLaunchAtLogin(launchAtLoginItem.state != .on)
    }

    @objc private func menuDiagnoseClicked() {
        showDiagnoseWindow()
    }

    @objc private func menuQuitClicked() {
        NSApp.terminate(nil)
    }
}
