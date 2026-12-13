import Foundation
@_exported import SharingConfiguration

public enum HotspotStatus: String, Sendable, Equatable, CaseIterable {
    case off = "Off"
    case starting = "Starting"
    case on = "On"
    case stopping = "Stopping"
    case error = "Error"
    case checking = "Checking"

    public var cliStateName: String {
        switch self {
        case .on: return "on"
        case .off: return "off"
        case .starting: return "starting"
        case .stopping: return "stopping"
        case .error: return "error"
        case .checking: return "unknown"
        }
    }
}

public enum TetherState: Sendable, Equatable {
    case off
    case on
    case transition
    case unknown
}

public struct TetherInfo: Sendable, Equatable {
    public var state: TetherState
    public var clients: Int
    public var maxClients: Int
    public var sharingInterface: String?
    public var gatewayIP: String?
    public var activeLaunchdLabel: String?

    public init(
        state: TetherState,
        clients: Int = 0,
        maxClients: Int = SharingConstants.defaultMaxClients,
        sharingInterface: String? = nil,
        gatewayIP: String? = nil,
        activeLaunchdLabel: String? = nil
    ) {
        self.state = state
        self.clients = clients
        self.maxClients = maxClients
        self.sharingInterface = sharingInterface
        self.gatewayIP = gatewayIP
        self.activeLaunchdLabel = activeLaunchdLabel
    }
}

public enum InterfaceKind: String, Sendable, Equatable {
    case wifi
    case ethernet
    case usbTether
    case thunderbolt
    case cellular
    case other
}

public struct NetworkSource: Sendable, Equatable {
    public var id: String
    public var displayName: String
    public var kind: InterfaceKind
    public var isBuiltInWifi: Bool
    public var isOnline: Bool
    public var isPhysical: Bool
    public var isDefaultRoute: Bool
    public var isMetered: Bool
    public var ipv4Address: String?
    public var cidr: String?

    public init(
        id: String,
        displayName: String,
        kind: InterfaceKind,
        isBuiltInWifi: Bool = false,
        isOnline: Bool = false,
        isPhysical: Bool = true,
        isDefaultRoute: Bool = false,
        isMetered: Bool = false,
        ipv4Address: String? = nil,
        cidr: String? = nil
    ) {
        self.id = id
        self.displayName = displayName
        self.kind = kind
        self.isBuiltInWifi = isBuiltInWifi
        self.isOnline = isOnline
        self.isPhysical = isPhysical
        self.isDefaultRoute = isDefaultRoute
        self.isMetered = isMetered
        self.ipv4Address = ipv4Address
        self.cidr = cidr
    }

    /// True if this interface can serve as a hotspot uplink while `sharingDevice` broadcasts SoftAP.
    public func isEligibleUplink(forSharingDevice sharingDevice: String) -> Bool {
        guard !id.isEmpty, id != sharingDevice else { return false }
        if isBuiltInWifi { return false }
        if kind == .wifi && id == sharingDevice { return false }
        return true
    }
}

public struct WifiRadioStatus: Sendable, Equatable {
    public var interfaceName: String?
    public var powerOn: Bool
    public var countryCode: String?
    public var supportedChannels: [Int]
    public var currentChannel: Int?
    public var currentFrequencyKhz: UInt32?
    public var ssid: String?
    public var bssid: String?
    public var locationServicesRedacted: Bool

    public init(
        interfaceName: String? = nil,
        powerOn: Bool = false,
        countryCode: String? = nil,
        supportedChannels: [Int] = [],
        currentChannel: Int? = nil,
        currentFrequencyKhz: UInt32? = nil,
        ssid: String? = nil,
        bssid: String? = nil,
        locationServicesRedacted: Bool = false
    ) {
        self.interfaceName = interfaceName
        self.powerOn = powerOn
        self.countryCode = countryCode
        self.supportedChannels = supportedChannels
        self.currentChannel = currentChannel
        self.currentFrequencyKhz = currentFrequencyKhz
        self.ssid = ssid
        self.bssid = bssid
        self.locationServicesRedacted = locationServicesRedacted
    }
}

public struct AccessPointConfig: Sendable, Equatable {
    public var ssid: String
    public var passphrase: String
    public var band: WifiBandPreference
    public var channel: Int
    public var security: WifiSecurityType
    public var primaryInterface: String?
    public var sharingDevice: String

    public init(
        ssid: String,
        passphrase: String,
        band: WifiBandPreference = .auto,
        channel: Int = 11,
        security: WifiSecurityType = .wpa2,
        primaryInterface: String? = nil,
        sharingDevice: String = "en0"
    ) {
        self.ssid = ssid
        self.passphrase = passphrase
        self.band = band
        self.channel = channel
        self.security = security
        self.primaryInterface = primaryInterface
        self.sharingDevice = sharingDevice
    }
}

public struct ClientDevice: Sendable, Equatable {
    public var hostName: String
    public var ipAddress: String
    public var macAddress: String
    public var canonicalMac: String

    public init(hostName: String, ipAddress: String, macAddress: String) {
        self.hostName = SharingValidator.sanitizeDisplayName(hostName)
        self.ipAddress = ipAddress
        self.macAddress = SharingValidator.canonicalMac(macAddress) ?? macAddress.uppercased()
        self.canonicalMac = SharingValidator.compactMac(macAddress)
            ?? self.macAddress.replacingOccurrences(of: ":", with: "")
    }
}

public struct LaunchdServiceStatus: Sendable, Equatable {
    public var label: String
    public var loaded: Bool
    public var running: Bool
    public var pid: Int?
    public var lastExitCode: Int?

    public init(
        label: String,
        loaded: Bool,
        running: Bool,
        pid: Int? = nil,
        lastExitCode: Int? = nil
    ) {
        self.label = label
        self.loaded = loaded
        self.running = running
        self.pid = pid
        self.lastExitCode = lastExitCode
    }
}

public struct RouteInfo: Sendable, Equatable {
    public var destination: String
    public var gateway: String
    public var interfaceName: String
    public var isDefault: Bool
    public var isVpn: Bool

    public init(
        destination: String,
        gateway: String,
        interfaceName: String,
        isDefault: Bool,
        isVpn: Bool
    ) {
        self.destination = destination
        self.gateway = gateway
        self.interfaceName = interfaceName
        self.isDefault = isDefault
        self.isVpn = isVpn
    }
}

public struct FirewallStatus: Sendable, Equatable {
    public var pfEnabled: Bool
    public var applicationFirewallEnabled: Bool
    public var stealthMode: Bool

    public init(
        pfEnabled: Bool = false,
        applicationFirewallEnabled: Bool = false,
        stealthMode: Bool = false
    ) {
        self.pfEnabled = pfEnabled
        self.applicationFirewallEnabled = applicationFirewallEnabled
        self.stealthMode = stealthMode
    }
}

public protocol MacClock: AnyObject, Sendable {
    var monotonicMs: Int64 { get }
    var utcMs: Int64 { get }
    func sleep(milliseconds: Int) async
}

public final class SystemClock: MacClock, @unchecked Sendable {
    private let startUptimeNs: UInt64

    public init() {
        self.startUptimeNs = DispatchTime.now().uptimeNanoseconds
    }

    public var monotonicMs: Int64 {
        let now = DispatchTime.now().uptimeNanoseconds
        return Int64((now &- startUptimeNs) / 1_000_000)
    }

    public var utcMs: Int64 {
        Int64(Date().timeIntervalSince1970 * 1000.0)
    }

    public func sleep(milliseconds: Int) async {
        guard milliseconds > 0 else { return }
        try? await Task.sleep(nanoseconds: UInt64(milliseconds) * 1_000_000)
    }
}

public final class FakeClock: MacClock, @unchecked Sendable {
    private let lock = NSLock()
    private var _monotonicMs: Int64
    private var _utcMs: Int64

    public init(monotonicMs: Int64 = 1_000, utcMs: Int64 = 1_700_000_000_000) {
        self._monotonicMs = monotonicMs
        self._utcMs = utcMs
    }

    public var monotonicMs: Int64 {
        lock.withLock { _monotonicMs }
    }

    public var utcMs: Int64 {
        lock.withLock { _utcMs }
    }

    public func advance(monotonicMs: Int64, utcMs: Int64? = nil) {
        lock.withLock {
            _monotonicMs += monotonicMs
            _utcMs += utcMs ?? monotonicMs
        }
    }

    public func sleep(milliseconds: Int) async {
        advance(monotonicMs: Int64(milliseconds))
    }
}

public protocol MacPlatform: AnyObject {
    var isRoot: Bool { get }
    var osDescription: String { get }
    var logDirectoryPath: String { get }

    func readTetherInfo() -> TetherInfo
    func listNetworkSources() -> [NetworkSource]
    func readWifiRadio() -> WifiRadioStatus
    func readNatConfiguration() -> NatConfiguration?
    func readAccessPointConfig() -> AccessPointConfig
    func saveAccessPointConfig(_ config: AccessPointConfig) throws
    func listConnectedClients(sharingInterface: String?) -> [ClientDevice]
    func readLaunchdStatuses() -> [LaunchdServiceStatus]
    func readRoutes() -> [RouteInfo]
    func readFirewallStatus() -> FirewallStatus
    func probeDnsGateway(_ gateway: String, timeoutMs: UInt32) -> Int
    func runHelper(_ request: HelperRequest) async -> HelperResponse
    func readPreference(_ key: String) -> String?
    func writePreference(_ key: String, value: String?) throws
    func log(_ message: String)
    func startMonitoringNetworkChanges(_ onChange: @escaping @Sendable () -> Void)
    func stopMonitoringNetworkChanges()
}

/// Deterministic in-memory test double for `MacPlatform`.
public final class FakeMacPlatform: MacPlatform {
    public var isRoot: Bool = false
    public var osDescription: String = "macOS 14.6 (arm64)"
    public var logDirectoryPath: String

    public var tetherInfo: TetherInfo = TetherInfo(state: .off)
    public var sources: [NetworkSource] = []
    public var wifiRadio: WifiRadioStatus = WifiRadioStatus(
        interfaceName: "en0",
        powerOn: true,
        countryCode: "US",
        supportedChannels: [1, 6, 11, 36, 40, 44, 48, 149],
        currentChannel: 11,
        currentFrequencyKhz: 2_462_000,
        ssid: nil,
        bssid: nil,
        locationServicesRedacted: false
    )
    public var natConfig: NatConfiguration? = NatConfiguration(
        enabled: false,
        primaryInterface: "en5",
        sharingDevices: ["en0"],
        airPort: NatAirPortConfig(
            enabled: false,
            networkName: "MacHotspot",
            channel: 11,
            securityType: WifiSecurityType.wpa2.natPlistValue,
            keychainRef: SharingConstants.keychainService
        )
    )
    public var accessPoint: AccessPointConfig = AccessPointConfig(
        ssid: "MacHotspot",
        passphrase: "abcd-efgh-jkmn-pqrs",
        band: .band24,
        channel: 11,
        security: .wpa2,
        primaryInterface: "en5",
        sharingDevice: "en0"
    )
    public var clients: [ClientDevice] = []
    public var launchdStatuses: [LaunchdServiceStatus] = [
        LaunchdServiceStatus(label: "com.apple.InternetSharing", loaded: true, running: false)
    ]
    public var routes: [RouteInfo] = []
    public var firewallStatus: FirewallStatus = FirewallStatus()
    public var dnsProbeResult: Int = 1
    public var preferences: [String: String] = [:]
    public var logs: [String] = []
    public var helperRequests: [HelperRequest] = []
    public var helperHandler: ((HelperRequest) async -> HelperResponse)?
    private var networkChangeHandler: (@Sendable () -> Void)?

    public init(logDirectoryPath: String = NSTemporaryDirectory()) {
        self.logDirectoryPath = logDirectoryPath
    }

    public func readTetherInfo() -> TetherInfo { tetherInfo }
    public func listNetworkSources() -> [NetworkSource] { sources }
    public func readWifiRadio() -> WifiRadioStatus { wifiRadio }
    public func readNatConfiguration() -> NatConfiguration? { natConfig }
    public func readAccessPointConfig() -> AccessPointConfig { accessPoint }

    public func saveAccessPointConfig(_ config: AccessPointConfig) throws {
        accessPoint = config
    }

    public func listConnectedClients(sharingInterface: String?) -> [ClientDevice] {
        clients
    }

    public func readLaunchdStatuses() -> [LaunchdServiceStatus] { launchdStatuses }
    public func readRoutes() -> [RouteInfo] { routes }
    public func readFirewallStatus() -> FirewallStatus { firewallStatus }

    public func probeDnsGateway(_ gateway: String, timeoutMs: UInt32) -> Int {
        dnsProbeResult
    }

    public func runHelper(_ request: HelperRequest) async -> HelperResponse {
        helperRequests.append(request)
        if let handler = helperHandler {
            return await handler(request)
        }
        switch request.action {
        case .start:
            let bridge = request.expectedBridgeInterface ?? SharingConstants.defaultSharingInterface
            tetherInfo = TetherInfo(
                state: .on,
                clients: clients.count,
                maxClients: SharingConstants.defaultMaxClients,
                sharingInterface: bridge,
                gatewayIP: SharingConstants.defaultGatewayIP,
                activeLaunchdLabel: SharingConstants.internetSharingLabels[0]
            )
            return HelperResponse(
                ok: true,
                code: "ok",
                message: "Internet Sharing started.",
                activeLabel: SharingConstants.internetSharingLabels[0],
                sharingInterface: bridge,
                gatewayIP: SharingConstants.defaultGatewayIP
            )
        case .stop:
            tetherInfo = TetherInfo(state: .off)
            return HelperResponse(ok: true, code: "ok", message: "Internet Sharing stopped.")
        case .configure:
            return HelperResponse(ok: true, code: "ok", message: "Configuration saved.")
        case .repairNat:
            tetherInfo = TetherInfo(state: .off)
            return HelperResponse(ok: true, code: "ok", message: "NAT configuration repaired.")
        }
    }

    public func readPreference(_ key: String) -> String? {
        preferences[key]
    }

    public func writePreference(_ key: String, value: String?) throws {
        if let value {
            preferences[key] = value
        } else {
            preferences.removeValue(forKey: key)
        }
    }

    public func log(_ message: String) {
        logs.append(message)
    }

    public func startMonitoringNetworkChanges(_ onChange: @escaping @Sendable () -> Void) {
        networkChangeHandler = onChange
    }

    public func stopMonitoringNetworkChanges() {
        networkChangeHandler = nil
    }

    public func triggerNetworkChange() {
        networkChangeHandler?()
    }
}
