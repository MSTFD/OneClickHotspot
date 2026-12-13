import Foundation
import SharingConfiguration

public enum DiagnosticVerdict: String, Sendable, Equatable {
    case pass
    case warn
    case fail
    case cantCheck
    case skipped

    public var label: String {
        switch self {
        case .pass: return "OK"
        case .warn: return "Warning"
        case .fail: return "Problem"
        case .cantCheck: return "Can't check"
        case .skipped: return "Skipped"
        }
    }
}

public struct DiagnosticCheck: Sendable, Equatable, Identifiable {
    public let id: String
    public let name: String
    public let verdict: DiagnosticVerdict
    public let detail: String
    public let actionTitle: String?
    public let settingsURL: String?
    public let repairAction: HelperAction?

    public init(
        id: String,
        name: String,
        verdict: DiagnosticVerdict,
        detail: String,
        actionTitle: String? = nil,
        settingsURL: String? = nil,
        repairAction: HelperAction? = nil
    ) {
        self.id = id
        self.name = name
        self.verdict = verdict
        self.detail = detail
        self.actionTitle = actionTitle
        self.settingsURL = settingsURL
        self.repairAction = repairAction
    }
}

public enum MacSettingsDeepLink {
    public static let sharing = "x-apple.systempreferences:com.apple.Sharing-Settings.extension"
    public static let locationPrivacy = "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_LocationServices"
    public static let network = "x-apple.systempreferences:com.apple.Network-Settings.extension"
    public static let loginItems = "x-apple.systempreferences:com.apple.LoginItems-Settings.extension"
}

public enum MacDiagnostics {
    public static func runAll(
        platform: MacPlatform,
        selectedUplinkId: String? = nil
    ) -> [DiagnosticCheck] {
        let radio = platform.readWifiRadio()
        let sources = platform.listNetworkSources()
        let tether = platform.readTetherInfo()
        let nat = platform.readNatConfiguration()
        let launchd = platform.readLaunchdStatuses()
        let routes = platform.readRoutes()
        let firewall = platform.readFirewallStatus()
        let ap = platform.readAccessPointConfig()

        return [
            checkWifiRadio(radio),
            checkUplinkRequirement(radio: radio, sources: sources, selectedUplinkId: selectedUplinkId),
            checkLocationServices(radio),
            checkSharingDaemonAndNat(tether: tether, nat: nat, launchd: launchd),
            checkSharingBridge(tether: tether, nat: nat),
            checkVpnRoutes(routes: routes, gateway: tether.gatewayIP ?? SharingConstants.defaultGatewayIP),
            checkSubnetConflict(sources: sources, gateway: tether.gatewayIP ?? SharingConstants.defaultGatewayIP),
            checkFirewall(firewall),
            checkDnsGateway(platform: platform, tether: tether),
            checkChannelAndSecurity(radio: radio, ap: ap),
        ]
    }

    public static func helperApprovalCheck(approvalRequired: Bool) -> DiagnosticCheck {
        if approvalRequired {
            return DiagnosticCheck(
                id: "helper-approval",
                name: "Privileged helper approval (Login Items)",
                verdict: .warn,
                detail: "macOS requires you to allow One Click Hotspot's background helper in System Settings -> General -> Login Items before Internet Sharing can be controlled.",
                actionTitle: "Open Login Items Settings",
                settingsURL: MacSettingsDeepLink.loginItems
            )
        }
        return DiagnosticCheck(
            id: "helper-approval",
            name: "Privileged helper approval (Login Items)",
            verdict: .pass,
            detail: "Privileged background helper is approved."
        )
    }

    private static func checkWifiRadio(_ radio: WifiRadioStatus) -> DiagnosticCheck {
        guard let iface = radio.interfaceName, !iface.isEmpty else {
            return DiagnosticCheck(
                id: "wifi-radio",
                name: "Wi-Fi radio & power",
                verdict: .fail,
                detail: "No Wi-Fi interface was detected by CoreWLAN.",
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }
        guard radio.powerOn else {
            return DiagnosticCheck(
                id: "wifi-radio",
                name: "Wi-Fi radio & power",
                verdict: .fail,
                detail: "Wi-Fi interface \(iface) is powered off. Turn Wi-Fi on so Internet Sharing can broadcast.",
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }
        let cc = radio.countryCode ?? "unknown"
        return DiagnosticCheck(
            id: "wifi-radio",
            name: "Wi-Fi radio & power",
            verdict: .pass,
            detail: "Wi-Fi interface \(iface) is powered on (country code: \(cc), \(radio.supportedChannels.count) supported channels)."
        )
    }

    private static func checkUplinkRequirement(
        radio: WifiRadioStatus,
        sources: [NetworkSource],
        selectedUplinkId: String?
    ) -> DiagnosticCheck {
        let sharingDev = radio.interfaceName ?? "en0"
        if let uplink = MacHotspotController.pickEligibleUplink(
            sources: sources,
            sharingDevice: sharingDev,
            preferredId: selectedUplinkId
        ) {
            let meteredNote = uplink.isMetered ? " (marked metered / Low Data Mode)" : ""
            return DiagnosticCheck(
                id: "uplink",
                name: "Shareable uplink connection",
                verdict: uplink.isMetered ? .warn : .pass,
                detail: "Eligible non-Wi-Fi uplink ready: \(uplink.displayName) (\(uplink.id))\(meteredNote).",
                actionTitle: uplink.isMetered ? "Open Network Settings" : nil,
                settingsURL: uplink.isMetered ? MacSettingsDeepLink.network : nil
            )
        }

        let hasBuiltInWifiOnline = sources.contains { $0.isOnline && ($0.isBuiltInWifi || $0.id == sharingDev) }
        if hasBuiltInWifiOnline {
            return DiagnosticCheck(
                id: "uplink",
                name: "Shareable uplink connection",
                verdict: .fail,
                detail: MacHotspotController.singleRadioMessage,
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }

        return DiagnosticCheck(
            id: "uplink",
            name: "Shareable uplink connection",
            verdict: .fail,
            detail: "No online Ethernet, USB/Thunderbolt NIC, iPhone USB tether, or secondary adapter was found.",
            actionTitle: "Open Network Settings",
            settingsURL: MacSettingsDeepLink.network
        )
    }

    private static func checkLocationServices(_ radio: WifiRadioStatus) -> DiagnosticCheck {
        if radio.locationServicesRedacted {
            return DiagnosticCheck(
                id: "location-services",
                name: "Location Services Wi-Fi visibility",
                verdict: .warn,
                detail: "macOS 14+ hides the current Wi-Fi SSID and BSSID from CoreWLAN until Location Services permission is granted. Internet Sharing still works, though nearby SSID detection is limited.",
                actionTitle: "Open Privacy & Security",
                settingsURL: MacSettingsDeepLink.locationPrivacy
            )
        }
        return DiagnosticCheck(
            id: "location-services",
            name: "Location Services Wi-Fi visibility",
            verdict: .pass,
            detail: "CoreWLAN radio inspection is available without unexpected redaction."
        )
    }

    private static func checkSharingDaemonAndNat(
        tether: TetherInfo,
        nat: NatConfiguration?,
        launchd: [LaunchdServiceStatus]
    ) -> DiagnosticCheck {
        let runningLabels = launchd.filter(\.running).map(\.label)
        let loadedLabels = launchd.filter(\.loaded).map(\.label)

        guard let nat else {
            return DiagnosticCheck(
                id: "sharing-nat",
                name: "Internet Sharing & NAT configuration",
                verdict: .warn,
                detail: "com.apple.nat.plist does not exist yet or could not be read. Save settings or repair NAT to initialize it.",
                actionTitle: "Repair NAT",
                settingsURL: MacSettingsDeepLink.sharing,
                repairAction: .repairNat
            )
        }

        let daemonRunning = !runningLabels.isEmpty
        if nat.enabled && !daemonRunning {
            return DiagnosticCheck(
                id: "sharing-nat",
                name: "Internet Sharing & NAT configuration",
                verdict: .fail,
                detail: "com.apple.nat.plist has NAT.Enabled = 1, but neither com.apple.InternetSharing nor com.apple.NetworkSharing is running.",
                actionTitle: "Repair NAT",
                settingsURL: MacSettingsDeepLink.sharing,
                repairAction: .repairNat
            )
        }

        if let primary = nat.primaryInterface, nat.sharingDevices.contains(primary) {
            return DiagnosticCheck(
                id: "sharing-nat",
                name: "Internet Sharing & NAT configuration",
                verdict: .fail,
                detail: "com.apple.nat.plist lists \(primary) as both PrimaryInterface and SharingDevices, which macOS cannot share over a single radio.",
                actionTitle: "Repair NAT",
                settingsURL: MacSettingsDeepLink.sharing,
                repairAction: .repairNat
            )
        }

        let stateDesc: String
        if daemonRunning {
            stateDesc = "Active daemon: \(runningLabels.joined(separator: ", "))."
        } else if !loadedLabels.isEmpty {
            stateDesc = "Loaded (idle): \(loadedLabels.joined(separator: ", "))."
        } else {
            stateDesc = "Internet Sharing daemon is currently stopped (normal when hotspot is off)."
        }

        return DiagnosticCheck(
            id: "sharing-nat",
            name: "Internet Sharing & NAT configuration",
            verdict: .pass,
            detail: "\(stateDesc) NAT.Enabled=\(nat.enabled ? 1 : 0), state=\(tether.state).",
            actionTitle: "Open Sharing Settings",
            settingsURL: MacSettingsDeepLink.sharing
        )
    }

    private static func checkSharingBridge(tether: TetherInfo, nat: NatConfiguration?) -> DiagnosticCheck {
        if tether.state != .on && nat?.enabled != true {
            return DiagnosticCheck(
                id: "sharing-bridge",
                name: "Sharing interface (bridge100)",
                verdict: .skipped,
                detail: "Hotspot is off; bridge100 is created by macOS when Internet Sharing starts."
            )
        }
        if let iface = tether.sharingInterface, !iface.isEmpty,
           let gw = tether.gatewayIP, !gw.isEmpty {
            return DiagnosticCheck(
                id: "sharing-bridge",
                name: "Sharing interface (bridge100)",
                verdict: .pass,
                detail: "Sharing interface \(iface) is up with gateway \(gw)."
            )
        }
        return DiagnosticCheck(
            id: "sharing-bridge",
            name: "Sharing interface (bridge100)",
            verdict: .fail,
            detail: MacHotspotController.unconfirmedStartMessage,
            actionTitle: "Repair NAT",
            settingsURL: MacSettingsDeepLink.sharing,
            repairAction: .repairNat
        )
    }

    private static func checkVpnRoutes(routes: [RouteInfo], gateway: String) -> DiagnosticCheck {
        let vpnRoutes = routes.filter(\.isVpn)
        guard !vpnRoutes.isEmpty else {
            return DiagnosticCheck(
                id: "vpn-routes",
                name: "VPN & split-tunnel routes",
                verdict: .pass,
                detail: "No active VPN tunnel routes (utun/ipsec/ppp/wg) detected."
            )
        }

        let defaultVpn = vpnRoutes.first(where: \.isDefault)
        let overlapping = vpnRoutes.first { route in
            let cidr = route.destination.contains("/") ? route.destination : "\(route.destination)/32"
            return (try? HotspotCoreBridge.cidrOverlaps(cidr: cidr, gateway: gateway)) == true
        }

        if let overlapping {
            return DiagnosticCheck(
                id: "vpn-routes",
                name: "VPN & split-tunnel routes",
                verdict: .fail,
                detail: "VPN interface \(overlapping.interfaceName) routes \(overlapping.destination), which overlaps the hotspot subnet around \(gateway).",
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }

        if let defaultVpn {
            return DiagnosticCheck(
                id: "vpn-routes",
                name: "VPN & split-tunnel routes",
                verdict: .warn,
                detail: "VPN interface \(defaultVpn.interfaceName) owns the default route. Connected hotspot clients may lose internet unless your VPN permits local NAT forwarding.",
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }

        let names = Array(Set(vpnRoutes.map(\.interfaceName))).sorted().joined(separator: ", ")
        return DiagnosticCheck(
            id: "vpn-routes",
            name: "VPN & split-tunnel routes",
            verdict: .pass,
            detail: "Split-tunnel VPN interface(s) detected (\(names)) with no overlap on the hotspot subnet."
        )
    }

    private static func checkSubnetConflict(sources: [NetworkSource], gateway: String) -> DiagnosticCheck {
        for source in sources where source.isOnline {
            guard let cidr = source.cidr, !cidr.isEmpty else { continue }
            if (try? HotspotCoreBridge.cidrOverlaps(cidr: cidr, gateway: gateway)) == true {
                return DiagnosticCheck(
                    id: "subnet-conflict",
                    name: "Hotspot subnet conflict (192.168.2.0/24)",
                    verdict: .fail,
                    detail: "Uplink \(source.displayName) (\(source.id)) uses \(cidr), which overlaps macOS Internet Sharing's \(gateway)/24 subnet.",
                    actionTitle: "Open Network Settings",
                    settingsURL: MacSettingsDeepLink.network
                )
            }
        }
        return DiagnosticCheck(
            id: "subnet-conflict",
            name: "Hotspot subnet conflict (192.168.2.0/24)",
            verdict: .pass,
            detail: "No active interface overlaps the \(gateway)/24 sharing subnet."
        )
    }

    private static func checkFirewall(_ firewall: FirewallStatus) -> DiagnosticCheck {
        if firewall.applicationFirewallEnabled && firewall.stealthMode {
            return DiagnosticCheck(
                id: "firewall",
                name: "Firewall (pf & Application Firewall)",
                verdict: .warn,
                detail: "macOS Application Firewall with Stealth Mode is enabled. If clients cannot obtain DHCP/DNS replies, verify Internet Sharing rules in System Settings.",
                actionTitle: "Open Network Settings",
                settingsURL: MacSettingsDeepLink.network
            )
        }
        if firewall.pfEnabled {
            return DiagnosticCheck(
                id: "firewall",
                name: "Firewall (pf & Application Firewall)",
                verdict: .pass,
                detail: "Packet Filter (pf) is active (normal while Internet Sharing NAT rules are loaded)."
            )
        }
        return DiagnosticCheck(
            id: "firewall",
            name: "Firewall (pf & Application Firewall)",
            verdict: .pass,
            detail: "No blocking firewall configuration detected."
        )
    }

    private static func checkDnsGateway(platform: MacPlatform, tether: TetherInfo) -> DiagnosticCheck {
        guard tether.state == .on, let gw = tether.gatewayIP, !gw.isEmpty else {
            return DiagnosticCheck(
                id: "dns-gateway",
                name: "DNS gateway probe",
                verdict: .skipped,
                detail: "DNS gateway probe runs while the hotspot is active."
            )
        }
        let result = platform.probeDnsGateway(gw, timeoutMs: 1_500)
        switch result {
        case 1:
            return DiagnosticCheck(
                id: "dns-gateway",
                name: "DNS gateway probe",
                verdict: .pass,
                detail: "Gateway \(gw) answered a live DNS lookup with a usable A record."
            )
        case 2:
            return DiagnosticCheck(
                id: "dns-gateway",
                name: "DNS gateway probe",
                verdict: .warn,
                detail: "Gateway \(gw) replied over UDP/53 but returned no usable A record (upstream DNS or captive portal may be blocking)."
            )
        default:
            return DiagnosticCheck(
                id: "dns-gateway",
                name: "DNS gateway probe",
                verdict: .fail,
                detail: "Gateway \(gw) did not answer a DNS query on UDP port 53. Check pf firewall rules and upstream DNS.",
                actionTitle: "Open Sharing Settings",
                settingsURL: MacSettingsDeepLink.sharing
            )
        }
    }

    private static func checkChannelAndSecurity(
        radio: WifiRadioStatus,
        ap: AccessPointConfig
    ) -> DiagnosticCheck {
        if let problem = MacHotspotController.credentialProblem(ssid: ap.ssid, passphrase: ap.passphrase) {
            return DiagnosticCheck(
                id: "channel-security",
                name: "Channel, band & Wi-Fi security",
                verdict: .warn,
                detail: "Saved hotspot credentials need attention: \(problem)"
            )
        }

        let bandLabel: String
        if let khz = radio.currentFrequencyKhz {
            switch HotspotCoreBridge.bandOf(kilohertz: khz) {
            case 24: bandLabel = "2.4 GHz"
            case 5: bandLabel = "5 GHz"
            case 6: bandLabel = "6 GHz"
            default: bandLabel = ap.band.rawValue
            }
        } else {
            bandLabel = ap.band.rawValue
        }

        if !radio.supportedChannels.isEmpty && ap.channel > 0 && !radio.supportedChannels.contains(ap.channel) {
            return DiagnosticCheck(
                id: "channel-security",
                name: "Channel, band & Wi-Fi security",
                verdict: .warn,
                detail: "Configured channel \(ap.channel) is not in the radio's supported channel list. macOS may fall back to channel 11."
            )
        }

        return DiagnosticCheck(
            id: "channel-security",
            name: "Channel, band & Wi-Fi security",
            verdict: .pass,
            detail: "Security: \(ap.security.rawValue), preferred band: \(bandLabel), channel: \(ap.channel)."
        )
    }
}
