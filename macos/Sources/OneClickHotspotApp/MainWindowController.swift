import AppKit
import Foundation
import OneClickHotspotCore
import ServiceManagement

@MainActor
final class MainWindowController: NSWindowController, NSWindowDelegate, NSTableViewDataSource, NSTableViewDelegate {
    private static let secretAutoHideSeconds: TimeInterval = 30.0

    private let platform: MacPlatform
    private let controller: MacHotspotController
    private let clipboard: PrivacyClipboard
    private let onOpenDiagnose: () -> Void
    private let onLaunchAtLoginChanged: (Bool) -> Void

    private let statusDot = NSView()
    private let statusLabel = NSTextField(labelWithString: "Checking hotspot...")
    private let messageLabel = NSTextField(wrappingLabelWithString: "Reading your macOS sharing settings.")
    private let toggleButton = NSButton(title: "Turn On", target: nil, action: nil)
    private let diagnoseButton = NSButton(title: "Diagnose...", target: nil, action: nil)
    private let loginItemsButton = NSButton(title: "Open Login Items...", target: nil, action: nil)

    private let ssidField = NSTextField()
    private let securePasswordField = NSSecureTextField()
    private let plainPasswordField = NSTextField()
    private let revealButton = NSButton(title: "Show", target: nil, action: nil)
    private let copyButton = NSButton(title: "Copy", target: nil, action: nil)
    private let generateButton = NSButton(title: "Generate", target: nil, action: nil)
    private let bandPopup = NSPopUpButton()
    private let securityPopup = NSPopUpButton()
    private let uplinkPopup = NSPopUpButton()
    private let validationLabel = NSTextField(wrappingLabelWithString: "")
    private let saveButton = NSButton(title: "Save Settings", target: nil, action: nil)

    private let qrImageView = NSImageView()
    private let qrToggleButton = NSButton(title: "Show QR Code", target: nil, action: nil)
    private let qrNoteLabel = NSTextField(wrappingLabelWithString: "QR code is hidden for privacy. Auto-hides after 30 s.")

    private let launchAtLoginCheck = NSButton(checkboxWithTitle: "Launch at login", target: nil, action: nil)
    private let notifyJoinCheck = NSButton(checkboxWithTitle: "Alert when a new device joins (count only)", target: nil, action: nil)
    private let autoOffPopup = NSPopUpButton()

    private let devicesHeading = NSTextField(labelWithString: "Connected devices (0)")
    private let devicesTable = NSTableView()

    private var passwordRevealed = false
    private var qrRevealed = false
    private var secretTimer: Timer?
    private var eligibleUplinks: [NetworkSource] = []
    private var displayedClients: [ClientDevice] = []
    private var resignObserver: NSObjectProtocol?

    init(
        platform: MacPlatform,
        controller: MacHotspotController,
        clipboard: PrivacyClipboard,
        onOpenDiagnose: @escaping () -> Void,
        onLaunchAtLoginChanged: @escaping (Bool) -> Void
    ) {
        self.platform = platform
        self.controller = controller
        self.clipboard = clipboard
        self.onOpenDiagnose = onOpenDiagnose
        self.onLaunchAtLoginChanged = onLaunchAtLoginChanged

        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 760, height: 700),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "One Click Hotspot"
        window.minSize = NSSize(width: 620, height: 560)
        window.isReleasedWhenClosed = false
        window.sharingType = .readOnly
        window.center()

        super.init(window: window)
        window.delegate = self

        buildUI()
        wireActions()
        loadInitialValues()
        observeAppDeactivation()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    deinit {
        if let obs = resignObserver {
            NotificationCenter.default.removeObserver(obs)
        }
    }

    private func buildUI() {
        let rootView = NSView(frame: NSRect(x: 0, y: 0, width: 760, height: 700))
        rootView.wantsLayer = true
        rootView.layer?.backgroundColor = NSColor.windowBackgroundColor.cgColor

        let scrollView = NSScrollView()
        scrollView.translatesAutoresizingMaskIntoConstraints = false
        scrollView.hasVerticalScroller = true
        scrollView.drawsBackground = false

        let stack = NSStackView()
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 14
        stack.edgeInsets = NSEdgeInsets(top: 16, left: 18, bottom: 16, right: 18)
        stack.translatesAutoresizingMaskIntoConstraints = false

        let docView = NSView()
        docView.translatesAutoresizingMaskIntoConstraints = false
        docView.addSubview(stack)
        scrollView.documentView = docView

        rootView.addSubview(scrollView)
        NSLayoutConstraint.activate([
            scrollView.topAnchor.constraint(equalTo: rootView.topAnchor),
            scrollView.leadingAnchor.constraint(equalTo: rootView.leadingAnchor),
            scrollView.trailingAnchor.constraint(equalTo: rootView.trailingAnchor),
            scrollView.bottomAnchor.constraint(equalTo: rootView.bottomAnchor),

            stack.topAnchor.constraint(equalTo: docView.topAnchor),
            stack.leadingAnchor.constraint(equalTo: docView.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: docView.trailingAnchor),
            stack.bottomAnchor.constraint(equalTo: docView.bottomAnchor),
            docView.widthAnchor.constraint(equalTo: scrollView.contentView.widthAnchor),
        ])

        let headerCard = buildHeaderCard()
        let settingsAndQrRow = buildSettingsAndQrRow()
        let optionsCard = buildOptionsCard()
        let devicesCard = buildDevicesCard()

        for view in [headerCard, settingsAndQrRow, optionsCard, devicesCard] {
            stack.addArrangedSubview(view)
            view.widthAnchor.constraint(equalTo: stack.widthAnchor, constant: -36).isActive = true
        }

        let vc = NSViewController()
        vc.view = rootView
        contentViewController = vc
    }

    private func makeCard(wrapping child: NSView) -> NSBox {
        let box = NSBox()
        box.boxType = .custom
        box.cornerRadius = 10
        box.borderWidth = 1
        box.borderColor = .separatorColor
        box.fillColor = .controlBackgroundColor
        box.contentViewMargins = NSSize(width: 14, height: 12)
        box.translatesAutoresizingMaskIntoConstraints = false
        if let container = box.contentView {
            child.translatesAutoresizingMaskIntoConstraints = false
            container.addSubview(child)
            NSLayoutConstraint.activate([
                child.topAnchor.constraint(equalTo: container.topAnchor),
                child.bottomAnchor.constraint(equalTo: container.bottomAnchor),
                child.leadingAnchor.constraint(equalTo: container.leadingAnchor),
                child.trailingAnchor.constraint(equalTo: container.trailingAnchor),
            ])
        }
        return box
    }

    private func buildHeaderCard() -> NSView {
        let hStack = NSStackView()
        hStack.orientation = .horizontal
        hStack.alignment = .centerY
        hStack.spacing = 12
        hStack.translatesAutoresizingMaskIntoConstraints = false

        statusDot.wantsLayer = true
        statusDot.layer?.cornerRadius = 7
        statusDot.layer?.backgroundColor = NSColor.secondaryLabelColor.cgColor
        statusDot.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            statusDot.widthAnchor.constraint(equalToConstant: 14),
            statusDot.heightAnchor.constraint(equalToConstant: 14),
        ])

        statusLabel.font = .boldSystemFont(ofSize: 16)
        statusLabel.textColor = .labelColor
        statusLabel.setAccessibilityLabel("Hotspot status")

        messageLabel.font = .systemFont(ofSize: 12)
        messageLabel.textColor = .secondaryLabelColor
        messageLabel.setAccessibilityLabel("Hotspot status detail")

        let textStack = NSStackView(views: [statusLabel, messageLabel])
        textStack.orientation = .vertical
        textStack.alignment = .leading
        textStack.spacing = 4

        toggleButton.bezelStyle = .rounded
        toggleButton.keyEquivalent = "\r"
        toggleButton.setAccessibilityLabel("Toggle hotspot power")

        diagnoseButton.bezelStyle = .rounded
        diagnoseButton.setAccessibilityLabel("Open Diagnose window")

        loginItemsButton.bezelStyle = .rounded
        loginItemsButton.setAccessibilityLabel("Open Login Items in System Settings")
        loginItemsButton.isHidden = true

        let spacer = NSView()
        spacer.setContentHuggingPriority(.defaultLow, for: .horizontal)

        hStack.addArrangedSubview(statusDot)
        hStack.addArrangedSubview(textStack)
        hStack.addArrangedSubview(spacer)
        hStack.addArrangedSubview(loginItemsButton)
        hStack.addArrangedSubview(diagnoseButton)
        hStack.addArrangedSubview(toggleButton)

        return makeCard(wrapping: hStack)
    }

    private func buildSettingsAndQrRow() -> NSView {
        let row = NSStackView()
        row.orientation = .horizontal
        row.alignment = .top
        row.spacing = 14
        row.distribution = .fill
        row.translatesAutoresizingMaskIntoConstraints = false

        let settingsCard = buildSettingsCard()
        let qrCard = buildQrCard()
        qrCard.widthAnchor.constraint(equalToConstant: 248).isActive = true

        row.addArrangedSubview(settingsCard)
        row.addArrangedSubview(qrCard)
        return row
    }

    private func buildSettingsCard() -> NSView {
        let title = NSTextField(labelWithString: "Network settings")
        title.font = .boldSystemFont(ofSize: 13)
        title.textColor = .labelColor

        ssidField.placeholderString = "Hotspot SSID (1-32 UTF-8 bytes)"
        ssidField.setAccessibilityLabel("Network name SSID")
        ssidField.widthAnchor.constraint(greaterThanOrEqualToConstant: 220).isActive = true

        securePasswordField.placeholderString = "8-63 printable ASCII characters"
        securePasswordField.setAccessibilityLabel("Wi-Fi password hidden")
        plainPasswordField.placeholderString = "8-63 printable ASCII characters"
        plainPasswordField.setAccessibilityLabel("Wi-Fi password visible")
        plainPasswordField.isHidden = true

        revealButton.bezelStyle = .rounded
        revealButton.setAccessibilityLabel("Show or hide password")
        copyButton.bezelStyle = .rounded
        copyButton.setAccessibilityLabel("Copy password to private clipboard")
        generateButton.bezelStyle = .rounded
        generateButton.setAccessibilityLabel("Generate a random password")

        let passwordFieldContainer = NSView()
        passwordFieldContainer.translatesAutoresizingMaskIntoConstraints = false
        securePasswordField.translatesAutoresizingMaskIntoConstraints = false
        plainPasswordField.translatesAutoresizingMaskIntoConstraints = false
        passwordFieldContainer.addSubview(securePasswordField)
        passwordFieldContainer.addSubview(plainPasswordField)
        NSLayoutConstraint.activate([
            passwordFieldContainer.widthAnchor.constraint(greaterThanOrEqualToConstant: 140),
            securePasswordField.topAnchor.constraint(equalTo: passwordFieldContainer.topAnchor),
            securePasswordField.bottomAnchor.constraint(equalTo: passwordFieldContainer.bottomAnchor),
            securePasswordField.leadingAnchor.constraint(equalTo: passwordFieldContainer.leadingAnchor),
            securePasswordField.trailingAnchor.constraint(equalTo: passwordFieldContainer.trailingAnchor),

            plainPasswordField.topAnchor.constraint(equalTo: passwordFieldContainer.topAnchor),
            plainPasswordField.bottomAnchor.constraint(equalTo: passwordFieldContainer.bottomAnchor),
            plainPasswordField.leadingAnchor.constraint(equalTo: passwordFieldContainer.leadingAnchor),
            plainPasswordField.trailingAnchor.constraint(equalTo: passwordFieldContainer.trailingAnchor),
        ])

        let passwordRow = NSStackView(views: [passwordFieldContainer, revealButton, copyButton, generateButton])
        passwordRow.orientation = .horizontal
        passwordRow.spacing = 6

        bandPopup.addItems(withTitles: WifiBandPreference.allCases.map(\.rawValue))
        bandPopup.setAccessibilityLabel("Wi-Fi band preference")

        securityPopup.addItems(withTitles: WifiSecurityType.allCases.map(\.rawValue))
        securityPopup.setAccessibilityLabel("Wi-Fi security mode")

        uplinkPopup.setAccessibilityLabel("Uplink network connection to share")

        validationLabel.font = .systemFont(ofSize: 11)
        validationLabel.textColor = .systemOrange
        validationLabel.isHidden = true

        saveButton.bezelStyle = .rounded
        saveButton.setAccessibilityLabel("Save network settings")

        let grid = NSGridView(views: [
            [NSTextField(labelWithString: "Network name (SSID):"), ssidField],
            [NSTextField(labelWithString: "Password:"), passwordRow],
            [NSTextField(labelWithString: "Band:"), bandPopup],
            [NSTextField(labelWithString: "Security:"), securityPopup],
            [NSTextField(labelWithString: "Connection to share:"), uplinkPopup],
        ])
        grid.rowSpacing = 8
        grid.columnSpacing = 10
        grid.column(at: 0).xPlacement = .trailing

        let vStack = NSStackView(views: [title, grid, validationLabel, saveButton])
        vStack.orientation = .vertical
        vStack.alignment = .leading
        vStack.spacing = 10

        return makeCard(wrapping: vStack)
    }

    private func buildQrCard() -> NSView {
        let title = NSTextField(labelWithString: "Scan to join")
        title.font = .boldSystemFont(ofSize: 13)
        title.alignment = .center

        qrImageView.imageScaling = .scaleProportionallyUpOrDown
        qrImageView.imageFrameStyle = .grayBezel
        qrImageView.translatesAutoresizingMaskIntoConstraints = false
        qrImageView.setAccessibilityLabel("Wi-Fi QR code hidden")
        qrImageView.setAccessibilityRole(.image)
        NSLayoutConstraint.activate([
            qrImageView.widthAnchor.constraint(equalToConstant: 192),
            qrImageView.heightAnchor.constraint(equalToConstant: 192),
        ])

        qrToggleButton.bezelStyle = .rounded
        qrToggleButton.setAccessibilityLabel("Show or hide Wi-Fi QR code")

        qrNoteLabel.font = .systemFont(ofSize: 11)
        qrNoteLabel.textColor = .secondaryLabelColor
        qrNoteLabel.alignment = .center

        let vStack = NSStackView(views: [title, qrImageView, qrToggleButton, qrNoteLabel])
        vStack.orientation = .vertical
        vStack.alignment = .centerX
        vStack.spacing = 8

        return makeCard(wrapping: vStack)
    }

    private func buildOptionsCard() -> NSView {
        let title = NSTextField(labelWithString: "Options")
        title.font = .boldSystemFont(ofSize: 13)

        autoOffPopup.addItems(withTitles: ["Never", "30 minutes", "1 hour", "2 hours", "4 hours"])
        autoOffPopup.setAccessibilityLabel("Turn hotspot off automatically")

        let autoOffRow = NSStackView(views: [
            NSTextField(labelWithString: "Turn off automatically:"),
            autoOffPopup,
        ])
        autoOffRow.orientation = .horizontal
        autoOffRow.spacing = 8

        launchAtLoginCheck.setAccessibilityLabel("Launch One Click Hotspot at login")
        notifyJoinCheck.setAccessibilityLabel("Alert when a new device joins")

        let vStack = NSStackView(views: [title, launchAtLoginCheck, notifyJoinCheck, autoOffRow])
        vStack.orientation = .vertical
        vStack.alignment = .leading
        vStack.spacing = 8

        return makeCard(wrapping: vStack)
    }

    private func buildDevicesCard() -> NSView {
        devicesHeading.font = .boldSystemFont(ofSize: 13)

        let hostCol = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("host"))
        hostCol.title = "Host name"
        hostCol.width = 220

        let ipCol = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("ip"))
        ipCol.title = "IP address"
        ipCol.width = 160

        let macCol = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("mac"))
        macCol.title = "MAC address"
        macCol.width = 180

        devicesTable.addTableColumn(hostCol)
        devicesTable.addTableColumn(ipCol)
        devicesTable.addTableColumn(macCol)
        devicesTable.dataSource = self
        devicesTable.delegate = self
        devicesTable.usesAlternatingRowBackgroundColors = true
        devicesTable.setAccessibilityLabel("Connected devices list")

        let scroll = NSScrollView()
        scroll.documentView = devicesTable
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.heightAnchor.constraint(equalToConstant: 120).isActive = true

        let note = NSTextField(labelWithString: "To disconnect every device, generate a new password and save.")
        note.font = .systemFont(ofSize: 11)
        note.textColor = .secondaryLabelColor

        let vStack = NSStackView(views: [devicesHeading, scroll, note])
        vStack.orientation = .vertical
        vStack.alignment = .leading
        vStack.spacing = 8
        scroll.widthAnchor.constraint(equalTo: vStack.widthAnchor).isActive = true

        return makeCard(wrapping: vStack)
    }

    private func wireActions() {
        toggleButton.target = self
        toggleButton.action = #selector(toggleClicked)

        diagnoseButton.target = self
        diagnoseButton.action = #selector(diagnoseClicked)

        loginItemsButton.target = self
        loginItemsButton.action = #selector(openLoginItemsClicked)

        revealButton.target = self
        revealButton.action = #selector(revealClicked)

        copyButton.target = self
        copyButton.action = #selector(copyClicked)

        generateButton.target = self
        generateButton.action = #selector(generateClicked)

        saveButton.target = self
        saveButton.action = #selector(saveClicked)

        qrToggleButton.target = self
        qrToggleButton.action = #selector(qrToggleClicked)

        uplinkPopup.target = self
        uplinkPopup.action = #selector(uplinkChanged)

        autoOffPopup.target = self
        autoOffPopup.action = #selector(autoOffChanged)

        launchAtLoginCheck.target = self
        launchAtLoginCheck.action = #selector(launchAtLoginToggled)

        notifyJoinCheck.target = self
        notifyJoinCheck.action = #selector(notifyJoinToggled)
    }

    private func observeAppDeactivation() {
        resignObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didResignActiveNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                self?.hideSecrets()
            }
        }
    }

    private func loadInitialValues() {
        let ap = platform.readAccessPointConfig()
        ssidField.stringValue = ap.ssid
        securePasswordField.stringValue = ap.passphrase
        plainPasswordField.stringValue = ap.passphrase
        if let bandIdx = WifiBandPreference.allCases.firstIndex(of: ap.band) {
            bandPopup.selectItem(at: bandIdx)
        }
        if let secIdx = WifiSecurityType.allCases.firstIndex(of: ap.security) {
            securityPopup.selectItem(at: secIdx)
        }
        if let autoIdx = MacHotspotController.autoOffChoicesMinutes.firstIndex(of: controller.autoOffMinutes) {
            autoOffPopup.selectItem(at: autoIdx)
        }
        notifyJoinCheck.state = controller.watchClients ? .on : .off
        refreshLaunchAtLoginState()
        refreshUplinks()
        refreshState()
    }

    func refreshLaunchAtLoginState() {
        if Bundle.main.bundleURL.pathExtension == "app" {
            launchAtLoginCheck.state = (SMAppService.mainApp.status == .enabled) ? .on : .off
        } else {
            launchAtLoginCheck.state = .off
        }
    }

    func refreshUplinks() {
        let sharingDev = platform.readWifiRadio().interfaceName ?? "en0"
        let sources = platform.listNetworkSources()
        eligibleUplinks = sources.filter { $0.isEligibleUplink(forSharingDevice: sharingDev) }

        uplinkPopup.removeAllItems()
        if eligibleUplinks.isEmpty {
            uplinkPopup.addItem(withTitle: "No Ethernet / USB / secondary uplink detected")
            uplinkPopup.isEnabled = false
        } else {
            uplinkPopup.isEnabled = true
            uplinkPopup.addItem(withTitle: "Automatic (best eligible uplink)")
            for src in eligibleUplinks {
                let statusTag = src.isOnline ? "online" : "offline"
                let meterTag = src.isMetered ? ", metered" : ""
                uplinkPopup.addItem(withTitle: "\(src.displayName) (\(src.id) - \(statusTag)\(meterTag))")
            }
            if let selected = controller.selectedUplinkId,
               let idx = eligibleUplinks.firstIndex(where: { $0.id == selected }) {
                uplinkPopup.selectItem(at: idx + 1)
            } else {
                uplinkPopup.selectItem(at: 0)
            }
        }
    }

    func refreshState() {
        switch controller.status {
        case .on:
            statusLabel.stringValue = "Hotspot is On"
            statusDot.layer?.backgroundColor = NSColor.systemGreen.cgColor
            toggleButton.title = "Turn Off"
        case .off:
            statusLabel.stringValue = "Hotspot is Off"
            statusDot.layer?.backgroundColor = NSColor.secondaryLabelColor.cgColor
            toggleButton.title = "Turn On"
        case .starting:
            statusLabel.stringValue = "Turning On..."
            statusDot.layer?.backgroundColor = NSColor.systemOrange.cgColor
            toggleButton.title = "Turning On..."
        case .stopping:
            statusLabel.stringValue = "Turning Off..."
            statusDot.layer?.backgroundColor = NSColor.systemOrange.cgColor
            toggleButton.title = "Turning Off..."
        case .error:
            statusLabel.stringValue = "Hotspot Problem"
            statusDot.layer?.backgroundColor = NSColor.systemRed.cgColor
            toggleButton.title = "Turn On"
        case .checking:
            statusLabel.stringValue = "Checking Hotspot..."
            statusDot.layer?.backgroundColor = NSColor.secondaryLabelColor.cgColor
            toggleButton.title = "Turn On"
        }

        messageLabel.stringValue = controller.message
        loginItemsButton.isHidden = !controller.helperApprovalRequired
        toggleButton.isEnabled = !controller.busy
        saveButton.isEnabled = !controller.busy

        displayedClients = controller.clients
        devicesHeading.stringValue = "Connected devices (\(displayedClients.count)/\(controller.maxClients))"
        devicesTable.reloadData()
    }

    // MARK: - Privacy Parity (sharingType = .none + 30s auto-hide + QR wipe)

    private var currentPasswordValue: String {
        passwordRevealed ? plainPasswordField.stringValue : securePasswordField.stringValue
    }

    private func updateCaptureProtection() {
        let revealing = passwordRevealed || qrRevealed
        window?.sharingType = revealing ? .none : .readOnly
        if revealing {
            armSecretAutoHideTimer()
        } else {
            secretTimer?.invalidate()
            secretTimer = nil
        }
    }

    private func armSecretAutoHideTimer() {
        secretTimer?.invalidate()
        secretTimer = Timer.scheduledTimer(
            withTimeInterval: Self.secretAutoHideSeconds,
            repeats: false
        ) { [weak self] _ in
            Task { @MainActor in
                self?.hideSecrets()
            }
        }
    }

    func hideSecrets() {
        if passwordRevealed {
            securePasswordField.stringValue = plainPasswordField.stringValue
            plainPasswordField.stringValue = ""
            plainPasswordField.isHidden = true
            securePasswordField.isHidden = false
            passwordRevealed = false
            revealButton.title = "Show"
        }
        if qrRevealed || qrImageView.image != nil {
            qrRevealed = false
            qrImageView.image = nil
            qrToggleButton.title = "Show QR Code"
            qrImageView.setAccessibilityLabel("Wi-Fi QR code hidden")
            qrNoteLabel.stringValue = "QR code is hidden for privacy. Auto-hides after 30 s."
        }
        updateCaptureProtection()
    }

    // MARK: - NSWindowDelegate

    func windowDidResignKey(_ notification: Notification) {
        hideSecrets()
    }

    func windowWillClose(_ notification: Notification) {
        hideSecrets()
    }

    // MARK: - Actions

    @objc private func toggleClicked() {
        Task {
            await controller.toggle()
            refreshUplinks()
            refreshState()
        }
    }

    @objc private func diagnoseClicked() {
        onOpenDiagnose()
    }

    @objc private func openLoginItemsClicked() {
        if let url = URL(string: MacSettingsDeepLink.loginItems) {
            NSWorkspace.shared.open(url)
        } else {
            SMAppService.openSystemSettingsLoginItems()
        }
    }

    @objc private func revealClicked() {
        if passwordRevealed {
            hideSecrets()
        } else {
            plainPasswordField.stringValue = securePasswordField.stringValue
            securePasswordField.isHidden = true
            plainPasswordField.isHidden = false
            passwordRevealed = true
            revealButton.title = "Hide"
            updateCaptureProtection()
        }
    }

    @objc private func copyClicked() {
        let secret = currentPasswordValue
        guard !secret.isEmpty else { return }
        clipboard.copySecret(secret)
        messageLabel.stringValue = "Password copied privately (auto-clears in 60 s)."
    }

    @objc private func generateClicked() {
        do {
            let generated = try HotspotCoreBridge.generatePassword()
            securePasswordField.stringValue = generated
            if passwordRevealed {
                plainPasswordField.stringValue = generated
            }
            if qrRevealed {
                renderCurrentQr()
            }
            validationLabel.isHidden = true
        } catch {
            validationLabel.stringValue = "Could not generate password."
            validationLabel.isHidden = false
        }
    }

    @objc private func saveClicked() {
        let ssid = ssidField.stringValue
        let pass = currentPasswordValue
        if let problem = MacHotspotController.credentialProblem(ssid: ssid, passphrase: pass) {
            validationLabel.stringValue = problem
            validationLabel.isHidden = false
            return
        }
        validationLabel.isHidden = true

        let band = WifiBandPreference.allCases[max(0, bandPopup.indexOfSelectedItem)]
        let security = WifiSecurityType.allCases[max(0, securityPopup.indexOfSelectedItem)]
        let sharingDev = platform.readWifiRadio().interfaceName ?? "en0"
        let config = AccessPointConfig(
            ssid: ssid,
            passphrase: pass,
            band: band,
            channel: band.defaultChannel,
            security: security,
            primaryInterface: controller.selectedUplinkId,
            sharingDevice: sharingDev
        )

        Task {
            _ = await controller.saveSettings(config)
            refreshState()
        }
    }

    @objc private func qrToggleClicked() {
        if qrRevealed {
            hideSecrets()
        } else {
            renderCurrentQr()
        }
    }

    private func renderCurrentQr() {
        let ssid = ssidField.stringValue
        let pass = currentPasswordValue
        if let problem = MacHotspotController.credentialProblem(ssid: ssid, passphrase: pass) {
            validationLabel.stringValue = problem
            validationLabel.isHidden = false
            return
        }
        validationLabel.isHidden = true

        let secIdx = max(0, securityPopup.indexOfSelectedItem)
        let security = WifiSecurityType.allCases[secIdx]
        do {
            // Set capture protection BEFORE displaying QR pixels.
            qrRevealed = true
            updateCaptureProtection()
            qrImageView.image = try QrImageRenderer.makeWifiQrImage(
                ssid: ssid,
                passphrase: pass,
                sae: security.isSaeOnly,
                pixels: 192
            )
            qrToggleButton.title = "Hide QR Code"
            qrImageView.setAccessibilityLabel("Wi-Fi QR code visible")
            qrNoteLabel.stringValue = "Window capture blocked. Hides automatically after 30 s."
        } catch {
            hideSecrets()
            validationLabel.stringValue = "Could not render QR code for these credentials."
            validationLabel.isHidden = false
        }
    }

    @objc private func uplinkChanged() {
        let idx = uplinkPopup.indexOfSelectedItem
        if idx <= 0 || idx - 1 >= eligibleUplinks.count {
            controller.setSelectedUplink(nil)
        } else {
            controller.setSelectedUplink(eligibleUplinks[idx - 1].id)
        }
    }

    @objc private func autoOffChanged() {
        let idx = autoOffPopup.indexOfSelectedItem
        if idx >= 0 && idx < MacHotspotController.autoOffChoicesMinutes.count {
            controller.setAutoOffMinutes(MacHotspotController.autoOffChoicesMinutes[idx])
        }
    }

    @objc private func launchAtLoginToggled() {
        onLaunchAtLoginChanged(launchAtLoginCheck.state == .on)
        refreshLaunchAtLoginState()
    }

    @objc private func notifyJoinToggled() {
        controller.setWatchClients(notifyJoinCheck.state == .on)
    }

    // MARK: - NSTableViewDataSource & Delegate

    func numberOfRows(in tableView: NSTableView) -> Int {
        displayedClients.count
    }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard row < displayedClients.count else { return nil }
        let client = displayedClients[row]
        let text: String
        switch tableColumn?.identifier.rawValue {
        case "host": text = client.hostName.isEmpty ? "Unknown device" : client.hostName
        case "ip": text = client.ipAddress
        case "mac": text = client.macAddress
        default: text = ""
        }
        let cellId = NSUserInterfaceItemIdentifier("DeviceCell")
        let field = (tableView.makeView(withIdentifier: cellId, owner: self) as? NSTextField)
            ?? NSTextField(labelWithString: "")
        field.identifier = cellId
        field.stringValue = text
        field.lineBreakMode = .byTruncatingTail
        return field
    }
}
