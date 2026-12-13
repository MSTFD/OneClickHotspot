import Foundation
import SharingConfiguration

public final class MacHotspotController {
    public static let autoOffChoicesMinutes = [0, 30, 60, 120, 240]
    public static let autoOffWarnMs: Int64 = 5 * 60 * 1000
    public static let wakeSettleMs: Int64 = 3_000
    public static let wakeDriftMs: Int64 = 20_000
    public static let autoOffLogMessage = "Auto-off: turned the hotspot off."

    public static let singleRadioMessage =
        "macOS cannot share a built-in Wi-Fi connection over the same Wi-Fi radio. " +
        "Connect Ethernet, a USB/Thunderbolt network adapter, iPhone USB tethering, or a second Wi-Fi adapter to share."

    public static let unconfirmedStartMessage =
        "Internet Sharing did not bring up a sharing interface (bridge100) with a gateway IPv4 address. " +
        "Run Diagnose or check System Settings > General > Sharing > Internet Sharing."

    private let platform: MacPlatform
    private let clock: MacClock

    public private(set) var status: HotspotStatus = .checking
    public private(set) var wanted: Bool = false
    public private(set) var busy: Bool = false
    public private(set) var message: String = "Reading your macOS sharing settings."
    public private(set) var meteredBlocked: Bool = false
    public private(set) var helperApprovalRequired: Bool = false
    public private(set) var activeSharingInterface: String?
    public private(set) var activeGatewayIP: String?
    public private(set) var activeUplinkId: String?
    public private(set) var clients: [ClientDevice] = []
    public private(set) var maxClients: Int = SharingConstants.defaultMaxClients
    public private(set) var autoOffMinutes: Int = 0
    public private(set) var autoOffActive: Bool = false
    public private(set) var autoOffRemainingMs: Int64 = 0

    public var interactive: Bool = true
    public var watchClients: Bool = false
    public var selectedUplinkId: String?
    public var confirmMetered: ((String) async -> Bool)?
    public var onChanged: (() -> Void)?
    /// Count-only alert callback. Never includes MAC addresses, IPs, or hostnames.
    public var onNewDevicesJoined: ((Int) -> Void)?

    private var seenClientMacs = Set<String>()
    private var seenClientsSeeded: Bool = false
    private var autoOffWarned: Bool = false
    private var autoOffPrevMonotonicMs: Int64 = 0
    private var autoOffPrevUtcMs: Int64 = 0
    private var suspending: Bool = false
    private var settleUntilMs: Int64 = 0
    private var lastPollMonotonicMs: Int64 = 0
    private var lastPollUtcMs: Int64 = 0
    private var hasPolled: Bool = false
    private var loggedStatus: HotspotStatus?

    public init(platform: MacPlatform, clock: MacClock = SystemClock()) {
        self.platform = platform
        self.clock = clock
        self.autoOffMinutes = Self.parseAutoOff(platform.readPreference("autoOff"))
        self.watchClients = platform.readPreference("notifyJoin") == "yes"
        self.selectedUplinkId = platform.readPreference("selectedUplink")
    }

    public static func parseAutoOff(_ raw: String?) -> Int {
        guard let raw, let minutes = Int(raw), autoOffChoicesMinutes.contains(minutes) else {
            return 0
        }
        return minutes
    }

    public var autoOffAt: Date? {
        guard autoOffActive else { return nil }
        let rem = currentAutoOffRemainingMs(now: clock.monotonicMs, utc: clock.utcMs)
        return Date(timeIntervalSince1970: Double(clock.utcMs + max(0, rem)) / 1000.0)
    }

    public func setAutoOffMinutes(_ minutes: Int) {
        let valid = Self.autoOffChoicesMinutes.contains(minutes) ? minutes : 0
        autoOffMinutes = valid
        try? platform.writePreference("autoOff", value: valid > 0 ? String(valid) : nil)
        clearAutoOff()
        if valid > 0 && (wanted || status == .on) {
            armAutoOff()
        }
        notifyChanged()
    }

    public func setWatchClients(_ enabled: Bool) {
        watchClients = enabled
        try? platform.writePreference("notifyJoin", value: enabled ? "yes" : nil)
        if !enabled {
            seenClientMacs.removeAll()
            seenClientsSeeded = false
        }
        notifyChanged()
    }

    public func setSelectedUplink(_ interfaceId: String?) {
        selectedUplinkId = interfaceId?.isEmpty == true ? nil : interfaceId
        try? platform.writePreference("selectedUplink", value: selectedUplinkId)
        notifyChanged()
    }

    /// Picks the best eligible non-built-in-Wi-Fi uplink using Rust `oh_pick_source`.
    public static func pickEligibleUplink(
        sources: [NetworkSource],
        sharingDevice: String,
        preferredId: String?
    ) -> NetworkSource? {
        let eligible = sources.filter { $0.isEligibleUplink(forSharingDevice: sharingDevice) }
        guard !eligible.isEmpty else { return nil }
        let flags: [UInt32] = eligible.map { src in
            var f: UInt32 = 0
            if src.isOnline { f |= 1 }
            if src.isPhysical { f |= 2 }
            if src.isDefaultRoute { f |= 4 }
            if let preferredId, src.id == preferredId { f |= 8 }
            return f
        }
        guard let idx = HotspotCoreBridge.pickBestSource(flags: flags), idx < eligible.count else {
            return nil
        }
        return eligible[idx]
    }

    /// Returns a human-readable credential validation problem, or nil if valid.
    public static func credentialProblem(ssid: String, passphrase: String) -> String? {
        switch HotspotCoreBridge.validate(ssid: ssid, passphrase: passphrase) {
        case 0:
            return nil
        case 1:
            return "Network name (SSID) must be 1 to 32 UTF-8 bytes without control characters."
        case 2:
            return "Password must be 8 to 63 printable ASCII characters."
        default:
            return "Network credentials could not be validated."
        }
    }

    public func poll() async {
        guard !busy else { return }

        let now = clock.monotonicMs
        let utc = clock.utcMs
        if hasPolled {
            let wallDelta = utc - lastPollUtcMs
            let monoDelta = now - lastPollMonotonicMs
            if wallDelta - monoDelta > Self.wakeDriftMs {
                // System woke from sleep without an explicit notification yet.
                handleWakeDetected(now: now)
            }
        }
        lastPollMonotonicMs = now
        lastPollUtcMs = utc
        hasPolled = true

        let info = platform.readTetherInfo()
        maxClients = info.maxClients > 0 ? info.maxClients : SharingConstants.defaultMaxClients
        activeSharingInterface = info.sharingInterface
        activeGatewayIP = info.gatewayIP

        switch info.state {
        case .on:
            status = .on
            if activeGatewayIP == nil {
                message = "Internet Sharing is running, waiting for gateway address."
            } else {
                message = "Hotspot is on."
            }
            if autoOffMinutes > 0 && !autoOffActive {
                armAutoOff()
            }
            refreshClients(sharingInterface: info.sharingInterface)
            if advanceAutoOff(now: now, utc: utc) {
                await expireAutoOff()
                return
            }
        case .off:
            if status != .error {
                status = .off
                message = "Hotspot is off."
            }
            clearClients()
            clearAutoOff()
        case .transition:
            status = wanted ? .starting : .stopping
            message = wanted ? "Turning hotspot on..." : "Turning hotspot off..."
        case .unknown:
            status = .checking
            message = "Checking macOS Internet Sharing status..."
        }

        recordStatusChangeIfNeeded()
        notifyChanged()
    }

    public func turnOn() async {
        guard !busy else {
            message = "Wait until the hotspot finishes its current operation."
            notifyChanged()
            return
        }
        if suspending {
            message = "Cannot turn on the hotspot while the Mac is going to sleep."
            notifyChanged()
            return
        }
        if clock.monotonicMs < settleUntilMs {
            message = "Waiting for network interfaces to settle after wake."
            notifyChanged()
            return
        }

        busy = true
        meteredBlocked = false
        status = .starting
        message = "Checking Wi-Fi radio and uplink..."
        notifyChanged()

        defer {
            busy = false
            recordStatusChangeIfNeeded()
            notifyChanged()
        }

        let radio = platform.readWifiRadio()
        guard let sharingDevice = radio.interfaceName, !sharingDevice.isEmpty else {
            status = .error
            wanted = false
            message = "No Wi-Fi interface was found on this Mac."
            return
        }
        guard radio.powerOn else {
            status = .error
            wanted = false
            message = "Wi-Fi is turned off. Turn Wi-Fi on before starting the hotspot."
            return
        }

        let sources = platform.listNetworkSources()
        guard let uplink = Self.pickEligibleUplink(
            sources: sources,
            sharingDevice: sharingDevice,
            preferredId: selectedUplinkId
        ) else {
            status = .error
            wanted = false
            let onlyWifiOnline = sources.contains { $0.isOnline && ($0.isBuiltInWifi || $0.id == sharingDevice) }
            message = onlyWifiOnline
                ? Self.singleRadioMessage
                : "No wired, USB tether, or secondary internet connection is available to share."
            platform.log("Start blocked: no eligible non-built-in-Wi-Fi uplink.")
            return
        }

        if uplink.isMetered {
            if !interactive {
                meteredBlocked = true
                status = .off
                wanted = false
                message = "Turn on in the app window to confirm data cost on a metered or Low Data Mode connection."
                platform.log("Start blocked in headless mode: metered/Low Data Mode uplink.")
                return
            }
            let prompt = "Your uplink connection (\(uplink.displayName)) is marked as metered or Low Data Mode. Turn the hotspot on anyway?"
            let allowed = await (confirmMetered?(prompt) ?? false)
            if !allowed {
                meteredBlocked = true
                status = .off
                wanted = false
                message = "Hotspot stayed off because the uplink is metered or in Low Data Mode."
                return
            }
        }

        var ap = platform.readAccessPointConfig()
        if let problem = Self.credentialProblem(ssid: ap.ssid, passphrase: ap.passphrase) {
            status = .error
            wanted = false
            message = problem
            return
        }
        ap.sharingDevice = sharingDevice
        ap.primaryInterface = uplink.id

        let request = HelperRequest(
            action: .start,
            primaryInterface: uplink.id,
            sharingDevice: sharingDevice,
            ssid: ap.ssid,
            passphrase: ap.passphrase,
            channel: ap.channel > 0 ? ap.channel : ap.band.defaultChannel,
            securityType: ap.security,
            keychainRef: SharingConstants.keychainService,
            expectedBridgeInterface: SharingConstants.defaultSharingInterface,
            verifyTimeoutMs: SharingConstants.defaultVerifyTimeoutMs
        )

        message = "Starting macOS Internet Sharing..."
        notifyChanged()

        let response = await platform.runHelper(request)
        helperApprovalRequired = !response.ok && (response.code == SharingConstants.helperApprovalRequiredCode)
        guard response.ok else {
            status = .error
            wanted = false
            message = response.message.isEmpty ? "Could not start Internet Sharing." : response.message
            platform.log("Start failed: \(response.code)")
            return
        }

        // Explicitly verify that the sharing interface (e.g. bridge100) came up with a gateway IPv4.
        let postInfo = platform.readTetherInfo()
        let verifiedInterface = response.sharingInterface ?? postInfo.sharingInterface
        let verifiedGateway = response.gatewayIP ?? postInfo.gatewayIP

        guard let iface = verifiedInterface, !iface.isEmpty,
              let gw = verifiedGateway, !gw.isEmpty else {
            _ = await platform.runHelper(HelperRequest(action: .stop))
            status = .error
            wanted = false
            activeSharingInterface = nil
            activeGatewayIP = nil
            message = Self.unconfirmedStartMessage
            platform.log("Start unconfirmed: sharing interface did not bring up an IPv4 gateway; rolled back with stop.")
            return
        }

        wanted = true
        status = .on
        activeUplinkId = uplink.id
        activeSharingInterface = iface
        activeGatewayIP = gw
        message = "Hotspot is on."
        seenClientMacs.removeAll()
        seenClientsSeeded = false
        if autoOffMinutes > 0 {
            armAutoOff()
        }
        refreshClients(sharingInterface: iface)
        platform.log("Hotspot started via \(response.activeLabel ?? SharingConstants.internetSharingLabels[0]).")
    }

    public func turnOff() async {
        guard !busy else {
            message = "Wait until the hotspot finishes its current operation."
            notifyChanged()
            return
        }

        busy = true
        status = .stopping
        message = "Stopping macOS Internet Sharing..."
        notifyChanged()

        defer {
            busy = false
            recordStatusChangeIfNeeded()
            notifyChanged()
        }

        let response = await platform.runHelper(HelperRequest(action: .stop))
        helperApprovalRequired = !response.ok && (response.code == SharingConstants.helperApprovalRequiredCode)
        if response.ok {
            wanted = false
            status = .off
            activeSharingInterface = nil
            activeGatewayIP = nil
            activeUplinkId = nil
            message = "Hotspot is off."
            clearClients()
            clearAutoOff()
            platform.log("Hotspot stopped.")
        } else {
            status = .error
            message = response.message.isEmpty ? "Could not stop Internet Sharing." : response.message
            platform.log("Stop failed: \(response.code)")
        }
    }

    public func toggle() async {
        let currentlyOn = status == .on || platform.readTetherInfo().state == .on
        if currentlyOn {
            await turnOff()
        } else {
            await turnOn()
        }
    }

    public func saveSettings(_ config: AccessPointConfig) async -> Bool {
        guard !busy else {
            message = "Wait until the hotspot finishes its current operation."
            notifyChanged()
            return false
        }
        if let problem = Self.credentialProblem(ssid: config.ssid, passphrase: config.passphrase) {
            message = problem
            notifyChanged()
            return false
        }

        busy = true
        defer {
            busy = false
            notifyChanged()
        }

        do {
            try platform.saveAccessPointConfig(config)
        } catch {
            message = "Could not save hotspot credentials to Keychain."
            platform.log("Keychain save failed.")
            return false
        }

        let request = HelperRequest(
            action: .configure,
            primaryInterface: config.primaryInterface ?? selectedUplinkId,
            sharingDevice: config.sharingDevice,
            ssid: config.ssid,
            passphrase: config.passphrase,
            channel: config.channel > 0 ? config.channel : config.band.defaultChannel,
            securityType: config.security,
            keychainRef: SharingConstants.keychainService
        )
        let response = await platform.runHelper(request)
        helperApprovalRequired = !response.ok && (response.code == SharingConstants.helperApprovalRequiredCode)
        if response.ok {
            message = status == .on
                ? "Settings saved. Restart the hotspot for changes to take effect."
                : "Settings saved."
            platform.log("Settings updated.")
            return true
        } else {
            message = response.message.isEmpty ? "Could not update NAT settings." : response.message
            platform.log("Configure failed: \(response.code)")
            return false
        }
    }

    public func repairNat() async -> HelperResponse {
        guard !busy else {
            return HelperResponse(ok: false, code: "busy", message: "Hotspot is busy.")
        }
        busy = true
        defer {
            busy = false
            notifyChanged()
        }
        let response = await platform.runHelper(HelperRequest(action: .repairNat))
        helperApprovalRequired = !response.ok && (response.code == SharingConstants.helperApprovalRequiredCode)
        if response.ok {
            wanted = false
            status = .off
            clearClients()
            clearAutoOff()
            message = "NAT configuration repaired. Turn the hotspot on when ready."
            platform.log("Fix for Internet Sharing & NAT: done.")
        } else {
            message = response.message
            platform.log("Fix for Internet Sharing & NAT: see the window for details.")
        }
        return response
    }

    public func willSleep() {
        suspending = true
        platform.log("The Mac is going to sleep.")
        notifyChanged()
    }

    public func didWake() {
        suspending = false
        handleWakeDetected(now: clock.monotonicMs)
        notifyChanged()
    }

    private func handleWakeDetected(now: Int64) {
        seenClientMacs.removeAll()
        seenClientsSeeded = false
        settleUntilMs = now + Self.wakeSettleMs
        platform.log("The Mac woke from sleep.")
    }

    /// Executes a headless command from CLI or local Unix socket IPC.
    /// Returns a `LocalCommandProtocol` reply byte (0 = OK, 4 = Metered, 5 = Busy, 6 = Failed).
    public func runHeadlessCommand(_ cmd: UInt8) async -> UInt8 {
        guard cmd == LocalCommandProtocol.cmdOn
            || cmd == LocalCommandProtocol.cmdOff
            || cmd == LocalCommandProtocol.cmdToggle else {
            return LocalCommandProtocol.replyFailed
        }
        if busy {
            return LocalCommandProtocol.replyBusy
        }

        let prevInteractive = interactive
        let prevConfirm = confirmMetered
        interactive = false
        confirmMetered = nil
        defer {
            interactive = prevInteractive
            confirmMetered = prevConfirm
        }

        let shouldTurnOn: Bool
        if cmd == LocalCommandProtocol.cmdOn {
            shouldTurnOn = true
        } else if cmd == LocalCommandProtocol.cmdOff {
            shouldTurnOn = false
        } else {
            shouldTurnOn = !(status == .on || platform.readTetherInfo().state == .on)
        }

        if shouldTurnOn {
            await turnOn()
            if meteredBlocked {
                return LocalCommandProtocol.replyMetered
            }
            return status == .on ? LocalCommandProtocol.replyOk : LocalCommandProtocol.replyFailed
        } else {
            await turnOff()
            return status == .off ? LocalCommandProtocol.replyOk : LocalCommandProtocol.replyFailed
        }
    }

    private func refreshClients(sharingInterface: String?) {
        let current = platform.listConnectedClients(sharingInterface: sharingInterface)
        clients = current

        guard watchClients else { return }

        let currentMacs = Set(current.map(\.canonicalMac).filter { !$0.isEmpty })
        if !seenClientsSeeded {
            seenClientMacs = currentMacs
            seenClientsSeeded = true
            return
        }

        let newlyJoined = currentMacs.subtracting(seenClientMacs)
        if !newlyJoined.isEmpty {
            seenClientMacs.formUnion(newlyJoined)
            onNewDevicesJoined?(newlyJoined.count)
        }
    }

    private func clearClients() {
        clients = []
        seenClientMacs.removeAll()
        seenClientsSeeded = false
    }

    private func armAutoOff() {
        guard autoOffMinutes > 0 else {
            clearAutoOff()
            return
        }
        autoOffActive = true
        autoOffWarned = false
        autoOffRemainingMs = Int64(autoOffMinutes) * 60_000
        autoOffPrevMonotonicMs = clock.monotonicMs
        autoOffPrevUtcMs = clock.utcMs
    }

    private func clearAutoOff() {
        autoOffActive = false
        autoOffWarned = false
        autoOffRemainingMs = 0
    }

    private func currentAutoOffRemainingMs(now: Int64, utc: Int64) -> Int64 {
        let monoStep = max(0, now - autoOffPrevMonotonicMs)
        let utcStep = max(0, utc - autoOffPrevUtcMs)
        return autoOffRemainingMs - max(monoStep, utcStep)
    }

    private func advanceAutoOff(now: Int64, utc: Int64) -> Bool {
        guard autoOffActive else { return false }
        autoOffRemainingMs = currentAutoOffRemainingMs(now: now, utc: utc)
        autoOffPrevMonotonicMs = now
        autoOffPrevUtcMs = utc
        if autoOffRemainingMs <= 0 {
            autoOffRemainingMs = 0
            return true
        }
        if autoOffRemainingMs <= Self.autoOffWarnMs && !autoOffWarned {
            autoOffWarned = true
            message = "Auto-off will turn the hotspot off in 5 minutes."
        }
        return false
    }

    private func expireAutoOff() async {
        clearAutoOff()
        await turnOff()
        if status == .off {
            platform.log(Self.autoOffLogMessage)
            message = "Auto-off turned the hotspot off."
            notifyChanged()
        }
    }

    private func recordStatusChangeIfNeeded() {
        if loggedStatus != status {
            loggedStatus = status
            platform.log("Status: \(status.rawValue)")
        }
    }

    private func notifyChanged() {
        onChanged?()
    }
}
