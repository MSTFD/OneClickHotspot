import Foundation
import OneClickHotspotCore
import XCTest

final class MacDiagnosticsTests: XCTestCase {
    func testHealthyEthernetHotspotPassesAllChecks() {
        let platform = FakeMacPlatform()
        platform.tetherInfo = TetherInfo(
            state: .on,
            clients: 1,
            maxClients: 8,
            sharingInterface: "bridge100",
            gatewayIP: "192.168.2.1",
            activeLaunchdLabel: "com.apple.InternetSharing"
        )
        platform.natConfig = NatConfiguration(
            enabled: true,
            primaryInterface: "en5",
            sharingDevices: ["en0"],
            airPort: NatAirPortConfig(
                enabled: true,
                networkName: "MacHotspot",
                channel: 11,
                securityType: "WPA2 PSK",
                keychainRef: SharingConstants.keychainService
            )
        )
        platform.launchdStatuses = [
            LaunchdServiceStatus(label: "com.apple.InternetSharing", loaded: true, running: true, pid: 412),
            LaunchdServiceStatus(label: "com.apple.NetworkSharing", loaded: false, running: false),
        ]
        platform.sources = [
            NetworkSource(
                id: "en5",
                displayName: "USB Ethernet",
                kind: .ethernet,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true,
                ipv4Address: "10.0.0.5",
                cidr: "10.0.0.5/24"
            )
        ]
        platform.dnsProbeResult = 1

        let checks = MacDiagnostics.runAll(platform: platform)
        XCTAssertEqual(checks.count, 10)
        XCTAssertFalse(checks.contains { $0.verdict == .fail })
        XCTAssertFalse(checks.contains { $0.verdict == .warn })
    }

    func testDetectsSingleRadioLocationRedactionVpnOverlapSubnetConflictAndNatMismatch() {
        let platform = FakeMacPlatform()
        platform.wifiRadio.locationServicesRedacted = true
        platform.sources = [
            NetworkSource(
                id: "en0",
                displayName: "Wi-Fi",
                kind: .wifi,
                isBuiltInWifi: true,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true,
                ipv4Address: "192.168.2.42",
                cidr: "192.168.2.42/24"
            )
        ]
        platform.natConfig = NatConfiguration(
            enabled: true,
            primaryInterface: "en0",
            sharingDevices: ["en0"]
        )
        platform.launchdStatuses = [
            LaunchdServiceStatus(label: "com.apple.InternetSharing", loaded: false, running: false),
            LaunchdServiceStatus(label: "com.apple.NetworkSharing", loaded: false, running: false),
        ]
        platform.routes = [
            RouteInfo(destination: "192.168.2.0/24", gateway: "link#12", interfaceName: "utun3", isDefault: false, isVpn: true)
        ]

        let checks = MacDiagnostics.runAll(platform: platform)
        let byId = Dictionary(uniqueKeysWithValues: checks.map { ($0.id, $0) })

        XCTAssertEqual(byId["uplink"]?.verdict, .fail)
        XCTAssertEqual(byId["uplink"]?.settingsURL, MacSettingsDeepLink.network)

        XCTAssertEqual(byId["location-services"]?.verdict, .warn)
        XCTAssertEqual(byId["location-services"]?.settingsURL, MacSettingsDeepLink.locationPrivacy)

        XCTAssertEqual(byId["sharing-nat"]?.verdict, .fail)
        XCTAssertEqual(byId["sharing-nat"]?.repairAction, .repairNat)
        XCTAssertEqual(byId["sharing-nat"]?.settingsURL, MacSettingsDeepLink.sharing)

        XCTAssertEqual(byId["vpn-routes"]?.verdict, .fail)
        XCTAssertEqual(byId["subnet-conflict"]?.verdict, .fail)
    }

    func testHelperApprovalCheckUsesLoginItemsDeepLink() {
        let warn = MacDiagnostics.helperApprovalCheck(approvalRequired: true)
        XCTAssertEqual(warn.id, "helper-approval")
        XCTAssertEqual(warn.verdict, .warn)
        XCTAssertEqual(warn.settingsURL, MacSettingsDeepLink.loginItems)

        let ok = MacDiagnostics.helperApprovalCheck(approvalRequired: false)
        XCTAssertEqual(ok.verdict, .pass)
        XCTAssertNil(ok.settingsURL)
    }

    #if os(macOS)
    func testSystemMacPlatformParsers() {
        let ifconfig = """
        en5: flags=8863<UP,BROADCAST,SMART,RUNNING,SIMPLEX,MULTICAST> mtu 1500
        \tinet 10.20.30.40 netmask 0xffffff00 broadcast 10.20.30.255
        bridge100: flags=8863<UP,BROADCAST,SMART,RUNNING,SIMPLEX,MULTICAST> mtu 1500
        \tinet 192.168.2.1 netmask 0xffffff00 broadcast 192.168.2.255
        """
        let parsedIf = SystemMacPlatform.parseIfconfigIPv4(ifconfig)
        XCTAssertEqual(parsedIf["en5"]?.ip, "10.20.30.40")
        XCTAssertEqual(parsedIf["en5"]?.mask, "255.255.255.0")
        XCTAssertEqual(parsedIf["bridge100"]?.ip, "192.168.2.1")
        XCTAssertEqual(SystemMacPlatform.ipv4Cidr(ip: "10.20.30.40", mask: "255.255.255.0"), "10.20.30.40/24")

        let netstat = """
        Routing tables

        Internet:
        Destination        Gateway            Flags               Netif Expire
        default            10.20.30.1         UGScg                 en5
        default            link#18            UGScIg              utun4
        192.168.2          link#14            UCS             bridge100
        192.168.2/24       link#18            UCS                 utun4
        """
        let routes = SystemMacPlatform.parseNetstatRoutes(netstat)
        XCTAssertEqual(routes.count, 4)
        XCTAssertTrue(routes[1].isDefault && routes[1].isVpn && routes[1].interfaceName == "utun4")
        XCTAssertEqual(routes[3].destination, "192.168.2.0/24")

        let runningOut = """
        system/com.apple.NetworkSharing = {
            state = running
            pid = 777
            last exit code = 0
        }
        """
        let status = SystemMacPlatform.parseLaunchctlPrint(label: "com.apple.NetworkSharing", output: runningOut)
        XCTAssertTrue(status.loaded)
        XCTAssertTrue(status.running)
        XCTAssertEqual(status.pid, 777)
    }
    #endif
}
