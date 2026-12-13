import Foundation
import OneClickHotspotCore
import XCTest

final class MacHotspotControllerTests: XCTestCase {
    func testSingleRadioBuiltInWifiOnlyIsRejected() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en0",
                displayName: "Wi-Fi",
                kind: .wifi,
                isBuiltInWifi: true,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true,
                ipv4Address: "192.168.1.25",
                cidr: "192.168.1.25/24"
            )
        ]

        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        await controller.turnOn()

        XCTAssertEqual(controller.status, .error)
        XCTAssertFalse(controller.wanted)
        XCTAssertEqual(controller.message, MacHotspotController.singleRadioMessage)
        XCTAssertTrue(platform.helperRequests.isEmpty)
    }

    func testEthernetUplinkStartsAndVerifiesBridgeInterface() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en0",
                displayName: "Wi-Fi",
                kind: .wifi,
                isBuiltInWifi: true,
                isOnline: true,
                isPhysical: true
            ),
            NetworkSource(
                id: "en5",
                displayName: "USB 10/100/1000 LAN",
                kind: .ethernet,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true,
                ipv4Address: "10.0.0.15",
                cidr: "10.0.0.15/24"
            ),
        ]

        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        await controller.turnOn()

        XCTAssertEqual(controller.status, .on)
        XCTAssertTrue(controller.wanted)
        XCTAssertEqual(controller.activeUplinkId, "en5")
        XCTAssertEqual(controller.activeSharingInterface, "bridge100")
        XCTAssertEqual(controller.activeGatewayIP, "192.168.2.1")
        XCTAssertEqual(platform.helperRequests.count, 1)
        XCTAssertEqual(platform.helperRequests[0].action, .start)
        XCTAssertEqual(platform.helperRequests[0].primaryInterface, "en5")
        XCTAssertEqual(platform.helperRequests[0].sharingDevice, "en0")
    }

    func testUnconfirmedStartReportsExplicitErrorWhenBridgeNeverAppears() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en5",
                displayName: "Thunderbolt Ethernet",
                kind: .thunderbolt,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true
            )
        ]
        platform.helperHandler = { _ in
            HelperResponse(
                ok: true,
                code: "ok",
                message: "Daemon started",
                activeLabel: "com.apple.InternetSharing",
                sharingInterface: nil,
                gatewayIP: nil
            )
        }
        platform.tetherInfo = TetherInfo(state: .off, sharingInterface: nil, gatewayIP: nil)

        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        await controller.turnOn()

        XCTAssertEqual(controller.status, .error)
        XCTAssertFalse(controller.wanted)
        XCTAssertEqual(controller.message, MacHotspotController.unconfirmedStartMessage)
        XCTAssertEqual(platform.helperRequests.map(\.action), [.start, .stop])
    }

    func testHelperApprovalRequiredSetsFlagAndClearsOnSuccess() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en5",
                displayName: "USB Ethernet",
                kind: .ethernet,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true
            )
        ]
        platform.helperHandler = { _ in
            HelperResponse(
                ok: false,
                code: SharingConstants.helperApprovalRequiredCode,
                message: "Approve One Click Hotspot's background helper in System Settings -> General -> Login Items, then try again."
            )
        }

        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        await controller.turnOn()
        XCTAssertEqual(controller.status, .error)
        XCTAssertTrue(controller.helperApprovalRequired)

        platform.helperHandler = nil
        await controller.turnOn()
        XCTAssertEqual(controller.status, .on)
        XCTAssertFalse(controller.helperApprovalRequired)
    }

    func testMeteredHeadlessExits4AndInteractivePrompts() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en6",
                displayName: "iPhone USB",
                kind: .usbTether,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true,
                isMetered: true
            )
        ]

        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        let reply = await controller.runHeadlessCommand(LocalCommandProtocol.cmdOn)
        XCTAssertEqual(reply, LocalCommandProtocol.replyMetered)
        XCTAssertEqual(CliCommand.exitCode(forReply: reply), CliExit.meteredConsentRequired)
        XCTAssertTrue(controller.meteredBlocked)
        XCTAssertTrue(platform.helperRequests.isEmpty)

        // Interactive confirmation allows start.
        var promptSeen = false
        controller.confirmMetered = { text in
            promptSeen = text.contains("iPhone USB")
            return true
        }
        await controller.turnOn()
        XCTAssertTrue(promptSeen)
        XCTAssertEqual(controller.status, .on)
    }

    func testAutoOffCountdownWarnsAndStopsHotspot() async {
        let clock = FakeClock()
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en5",
                displayName: "Ethernet",
                kind: .ethernet,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true
            )
        ]

        let controller = MacHotspotController(platform: platform, clock: clock)
        controller.setAutoOffMinutes(30)
        await controller.turnOn()
        XCTAssertEqual(controller.status, .on)
        XCTAssertTrue(controller.autoOffActive)

        // Advance 26 minutes -> 4 minutes left -> should warn once.
        clock.advance(monotonicMs: 26 * 60 * 1000)
        await controller.poll()
        XCTAssertEqual(controller.status, .on)
        XCTAssertTrue(controller.message.contains("5 minutes"))

        // Advance another 5 minutes -> expires and turns off.
        clock.advance(monotonicMs: 5 * 60 * 1000)
        await controller.poll()
        XCTAssertEqual(controller.status, .off)
        XCTAssertTrue(platform.logs.contains(MacHotspotController.autoOffLogMessage))
    }

    func testSleepWakeGatingAndCountOnlyNewDeviceAlerts() async {
        let clock = FakeClock()
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(
                id: "en5",
                displayName: "Ethernet",
                kind: .ethernet,
                isBuiltInWifi: false,
                isOnline: true,
                isPhysical: true,
                isDefaultRoute: true
            )
        ]
        platform.clients = [
            ClientDevice(hostName: "Laptop", ipAddress: "192.168.2.2", macAddress: "AA:BB:CC:DD:EE:01")
        ]

        let controller = MacHotspotController(platform: platform, clock: clock)
        var alertCounts: [Int] = []
        controller.setWatchClients(true)
        controller.onNewDevicesJoined = { count in
            alertCounts.append(count)
        }

        await controller.turnOn()
        // Baseline seeded with 1 existing device -> no alert yet.
        XCTAssertEqual(alertCounts, [])

        // Two unseen devices join -> single count-only alert with count 2.
        platform.clients.append(ClientDevice(hostName: "Phone", ipAddress: "192.168.2.3", macAddress: "AA:BB:CC:DD:EE:02"))
        platform.clients.append(ClientDevice(hostName: "Tablet", ipAddress: "192.168.2.4", macAddress: "AA:BB:CC:DD:EE:03"))
        await controller.poll()
        XCTAssertEqual(alertCounts, [2])

        // Sleep prevents start; wake requires settle window.
        await controller.turnOff()
        controller.willSleep()
        await controller.turnOn()
        XCTAssertNotEqual(controller.status, .on)

        controller.didWake()
        await controller.turnOn()
        XCTAssertNotEqual(controller.status, .on)

        clock.advance(monotonicMs: MacHotspotController.wakeSettleMs + 100)
        await controller.turnOn()
        XCTAssertEqual(controller.status, .on)
    }
}
