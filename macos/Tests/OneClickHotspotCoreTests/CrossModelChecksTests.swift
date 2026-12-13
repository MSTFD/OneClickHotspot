import Foundation
import OneClickHotspotCore
import SharingConfiguration
import XCTest

/// Independent cross-model checks of the macOS port (39ed497): exact boundaries and
/// adversarial inputs, through the public API only.
final class CrossModelChecksTests: XCTestCase {
    private static let rlo = String(UnicodeScalar(0x202E)!)
    private static let zwsp = String(UnicodeScalar(0x200B)!)
    private static let emoji = String(UnicodeScalar(0x1F600)!)

    // MARK: HotspotCoreBridge

    func testBridgeValidationCountsUtf8BytesAtTheBoundary() {
        let three = String(UnicodeScalar(0x65E5)!)
        XCTAssertEqual(HotspotCoreBridge.abiVersion(), 4)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: String(repeating: "a", count: 29) + three,
                                                  passphrase: "password"), 0)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: String(repeating: "a", count: 30) + three,
                                                  passphrase: "password"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "net" + Self.rlo, passphrase: "password"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "net", passphrase: " ~ ~ ~ ~"), 0)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "net", passphrase: "seven77"), 2)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "net", passphrase: String(repeating: "x", count: 64)), 2)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "", passphrase: ""), 1)
        // The helper's validator is the same native call.
        XCTAssertEqual(SharingValidator.validate(ssid: "net", passphrase: "tab\there1"), 2)
    }

    func testBridgeRenderRejectsOutOfRangePixelsAndSizesBuffersExactly() throws {
        XCTAssertThrowsError(try HotspotCoreBridge.renderQrBgra(payload: Data("x".utf8), pixels: 0)) {
            XCTAssertEqual($0 as? HotspotCoreBridge.Failure, .native(-87))
        }
        XCTAssertThrowsError(try HotspotCoreBridge.renderQrBgra(payload: Data("x".utf8), pixels: 4097)) {
            XCTAssertEqual($0 as? HotspotCoreBridge.Failure, .native(-87))
        }
        XCTAssertThrowsError(try HotspotCoreBridge.renderQrBgra(payload: Data(count: 1025), pixels: 100))
        // A tiny request still renders one pixel per module, so side exceeds pixels.
        let tiny = try HotspotCoreBridge.renderQrBgra(payload: Data(), pixels: 1)
        XCTAssertGreaterThan(tiny.side, 1)
        XCTAssertLessThanOrEqual(tiny.side, 61)
        XCTAssertEqual(tiny.bgra.count, tiny.side * tiny.side * 4)
        let wifi = try HotspotCoreBridge.renderWifiQrBgra(ssid: "Net", passphrase: "password", sae: true, pixels: 333)
        XCTAssertLessThanOrEqual(wifi.side, 333)
        XCTAssertEqual(wifi.bgra.count, wifi.side * wifi.side * 4)
        // Opaque: every fourth byte is 255.
        XCTAssertTrue(stride(from: 3, to: wifi.bgra.count, by: 4).allSatisfy { wifi.bgra[$0] == 255 })
    }

    func testBridgeEdgeInputsNeverCrash() throws {
        XCTAssertNil(HotspotCoreBridge.pickBestSource(flags: []))
        XCTAssertNil(HotspotCoreBridge.pickBestSource(flags: [UInt32](repeating: 3, count: 4097)))
        XCTAssertNil(HotspotCoreBridge.pickBestSource(flags: [2, 4, 8]))
        XCTAssertEqual(HotspotCoreBridge.pickBestSource(flags: [1, 3, 1 | 8]), 2)
        XCTAssertEqual(HotspotCoreBridge.probeDnsGateway("not-an-ip", timeoutMs: 1), 0)
        XCTAssertEqual(HotspotCoreBridge.probeDnsGateway(String(repeating: "1", count: 65), timeoutMs: 1), -87)
        XCTAssertThrowsError(try HotspotCoreBridge.cidrOverlaps(cidr: "10.0.0.0/33", gateway: "10.0.0.1"))
        XCTAssertTrue(try HotspotCoreBridge.cidrOverlaps(cidr: "192.168.2.0/24", gateway: SharingConstants.defaultGatewayIP))
        XCTAssertEqual(HotspotCoreBridge.sanitizeDisplayName(String(repeating: Self.emoji, count: 33)),
                       String(repeating: Self.emoji, count: 32))
        XCTAssertEqual(HotspotCoreBridge.sanitizeDisplayName("Ph" + Self.zwsp + "one" + Self.rlo), "Phone")
        XCTAssertEqual(SharingValidator.sanitizeDisplayName("a\u{0007}b"), "ab")
        let payload = try HotspotCoreBridge.wifiPayload(ssid: "a;b,c:d\"e\\f", passphrase: "p;w", sae: false)
        XCTAssertEqual(payload, "WIFI:T:WPA;S:a\\;b\\,c\\:d\\\"e\\\\f;P:p\\;w;;")
        for _ in 0..<64 {
            let password = try HotspotCoreBridge.generatePassword()
            XCTAssertEqual(password.count, 19)
            XCTAssertEqual(HotspotCoreBridge.validate(ssid: "net", passphrase: password), 0)
        }
    }

    // MARK: NatPlist

    private func plist(_ object: Any, format: PropertyListSerialization.PropertyListFormat = .xml) throws -> Data {
        try PropertyListSerialization.data(fromPropertyList: object, format: format, options: 0)
    }

    private func decode(_ data: Data) throws -> [String: Any] {
        try XCTUnwrap(PropertyListSerialization.propertyList(from: data, options: [], format: nil) as? [String: Any])
    }

    func testNatPlistUpdatePreservesUnrelatedKeysInBinaryPlistsAndStripsPlaintext() throws {
        let original: [String: Any] = [
            "Version": 3,
            "Other": ["Keep": "me"],
            "NAT": [
                "Enabled": 0,
                "SharingNetworkNumberStart": "192.168.2.2",
                "AirPort": [
                    "NetworkName": "Old",
                    "NetworkPassword": "plaintext-secret",
                    "Password": "another-secret",
                    "40BitEncrypt": 1,
                ],
            ],
        ]
        let updated = try NatPlist.updating(
            existingData: try plist(original, format: .binary),
            enabled: true,
            sharingDevices: ["en0", "", "en0", "en7"],
            ssid: "New",
            channel: 36,
            keychainRef: "ref",
            format: .binary
        )
        let root = try decode(updated)
        XCTAssertEqual(root["Version"] as? Int, 3)
        XCTAssertEqual((root["Other"] as? [String: String])?["Keep"], "me")
        let nat = try XCTUnwrap(root["NAT"] as? [String: Any])
        XCTAssertEqual(nat["SharingNetworkNumberStart"] as? String, "192.168.2.2")
        XCTAssertEqual(nat["SharingDevices"] as? [String], ["en0", "en7"])
        let airPort = try XCTUnwrap(nat["AirPort"] as? [String: Any])
        XCTAssertNil(airPort["NetworkPassword"])
        XCTAssertNil(airPort["Password"])
        XCTAssertEqual(airPort["40BitEncrypt"] as? Int, 1)
        XCTAssertEqual(airPort["NetworkName"] as? String, "New")
        XCTAssertEqual(airPort["NetworkPasswordKeychainRef"] as? String, "ref")
        let text = String(decoding: updated, as: UTF8.self)
        XCTAssertFalse(text.contains("plaintext-secret"))
        XCTAssertFalse(text.contains("another-secret"))
        let parsed = try NatPlist.parse(data: updated)
        XCTAssertTrue(parsed.enabled)
        XCTAssertEqual(parsed.airPort?.channel, 36)
        XCTAssertEqual(parsed.airPort?.keychainRef, "ref")
    }

    func testNatPlistRejectsMalformedInputWithoutWriting() throws {
        XCTAssertThrowsError(try NatPlist.parse(data: Data("not a plist <<<".utf8)))
        XCTAssertThrowsError(try NatPlist.parse(data: try plist(["a", "b"]))) {
            XCTAssertEqual($0 as? NatPlistError, .invalidRoot)
        }
        XCTAssertThrowsError(try NatPlist.parse(data: try plist(["NAT": "oops"]))) {
            XCTAssertEqual($0 as? NatPlistError, .invalidNatSection)
        }
        XCTAssertThrowsError(try NatPlist.updating(existingData: try plist(["NAT": [1, 2]]), enabled: true)) {
            XCTAssertEqual($0 as? NatPlistError, .invalidNatSection)
        }
        XCTAssertThrowsError(try NatPlist.updating(existingData: Data([0x00, 0x01, 0x02]), enabled: true))
        // No NAT section at all is an empty, disabled configuration.
        XCTAssertEqual(try NatPlist.parse(data: try plist(["Other": 1])), NatConfiguration())
        // Repair recovers from garbage into a clean, disabled, password-free state.
        let repaired = try decode(try NatPlist.repair(existingData: Data("garbage".utf8)))
        let nat = try XCTUnwrap(repaired["NAT"] as? [String: Any])
        XCTAssertEqual(nat["Enabled"] as? Int, 0)
        XCTAssertEqual(nat["SharingDevices"] as? [String], ["en0"])
        XCTAssertNil(nat["PrimaryInterface"])
    }

    func testNatPlistRepairDropsInvalidAndConflictingInterfaces() throws {
        let broken: [String: Any] = [
            "NAT": [
                "Enabled": 1,
                "PrimaryInterface": ["Device": "en0"],
                "SharingDevices": ["en0", "bad;name", "en0", "../x"],
                "AirPort": ["Channel": -4, "NetworkName": "Keep", "NetworkPassword": "leak"],
            ],
        ]
        let nat = try XCTUnwrap(try decode(try NatPlist.repair(existingData: try plist(broken)))["NAT"] as? [String: Any])
        XCTAssertEqual(nat["SharingDevices"] as? [String], ["en0"])
        // The uplink can't be the sharing radio, so it's dropped.
        XCTAssertNil(nat["PrimaryInterface"])
        let airPort = try XCTUnwrap(nat["AirPort"] as? [String: Any])
        XCTAssertEqual(airPort["Channel"] as? Int, 11)
        XCTAssertEqual(airPort["NetworkName"] as? String, "Keep")
        XCTAssertNil(airPort["NetworkPassword"])
    }

    // MARK: Lease and ARP parsers

    func testDhcpLeasesParserHandlesShortOctetsBadIpsAndHostileNames() {
        let leases = DhcpLeasesParser.parse("""
        {
        \tname=Ph\(Self.zwsp)one\(Self.rlo)
        \tip_address=192.168.2.3
        \thw_address=1,1:2:3:a:b:c
        \tlease=0x6560a1b2
        }
        {
        \tname=NoIp
        \thw_address=1,aa:bb:cc:dd:ee:ff
        }
        {
        \tname=BadIp
        \tip_address=256.1.1.1
        \thw_address=1,aa:bb:cc:dd:ee:01
        }
        {
        \tname=BadMac
        \tip_address=192.168.2.9
        \thw_address=1,zz:bb:cc:dd:ee:01
        }
        {
        \tname=Unterminated
        \tip_address=192.168.2.10
        \thw_address=1,aa:bb:cc:dd:ee:02
        """)
        XCTAssertEqual(leases.count, 1)
        XCTAssertEqual(leases.first?.name, "Phone")
        XCTAssertEqual(leases.first?.macAddress, "01:02:03:0A:0B:0C")
        XCTAssertEqual(leases.first?.leaseExpiry, 0x6560a1b2)
    }

    func testArpParserSkipsIncompleteFiltersInterfaceAndSanitizesHosts() {
        let output = """
        ? (192.168.2.3) at 1:2:3:4:5:6 on bridge100 ifscope [ethernet]
        evil\(Self.rlo)host (192.168.2.4) at a:b:c:d:e:f on bridge100 ifscope [ethernet]
        ? (192.168.2.5) at (incomplete) on bridge100 ifscope [ethernet]
        ? (192.168.1.1) at 0:11:22:33:44:55 on en0 ifscope [ethernet]
        ? (999.168.2.6) at 0:11:22:33:44:66 on bridge100 ifscope [ethernet]
        garbage line without parens
        ? (192.168.2.7) at 0:11:22:33:44 on bridge100 ifscope [ethernet]
        """
        let entries = ArpParser.parse(output, interfaceFilter: "bridge100")
        XCTAssertEqual(entries.map(\.ipAddress), ["192.168.2.3", "192.168.2.4"])
        XCTAssertEqual(entries[0].macAddress, "01:02:03:04:05:06")
        XCTAssertEqual(entries[0].hostName, "")
        XCTAssertEqual(entries[1].hostName, "evilhost")
        XCTAssertEqual(entries[1].macAddress, "0A:0B:0C:0D:0E:0F")
        XCTAssertEqual(ArpParser.parse(output).count, 3)
    }

    func testCanonicalMacAcceptsOnlyWellFormedAsciiForms() {
        XCTAssertEqual(SharingValidator.canonicalMac("aabb.ccdd.eeff"), "AA:BB:CC:DD:EE:FF")
        XCTAssertEqual(SharingValidator.canonicalMac(" aabbccddeeff\n"), "AA:BB:CC:DD:EE:FF")
        XCTAssertEqual(SharingValidator.canonicalMac("a-b-c-d-e-f"), "0A:0B:0C:0D:0E:0F")
        for bad in ["", "aa:bb:cc:dd:ee", "aa:bb:cc:dd:ee:ff:00", "aa:bb-cc:dd:ee:ff",
                    "aaa:bb:cc:dd:ee:ff", "gg:bb:cc:dd:ee:ff", "aabbccddeef", ":::::"] {
            XCTAssertNil(SharingValidator.canonicalMac(bad), bad)
        }
        XCTAssertFalse(SharingValidator.isValidInterfaceName("bridge100;rm"))
        XCTAssertFalse(SharingValidator.isValidInterfaceName(""))
        XCTAssertFalse(SharingValidator.isValidInterfaceName("en0 "))
        XCTAssertTrue(SharingValidator.isValidInterfaceName("bridge100"))
    }

    // MARK: MacHotspotController

    private func ethernet(id: String = "en5", metered: Bool = false) -> NetworkSource {
        NetworkSource(id: id, displayName: "Ethernet", kind: .ethernet, isOnline: true,
                      isPhysical: true, isDefaultRoute: true, isMetered: metered)
    }

    func testSecondWifiAdapterIsAnEligibleUplinkButTheSharingRadioIsNot() async {
        let platform = FakeMacPlatform()
        platform.sources = [
            NetworkSource(id: "en0", displayName: "Wi-Fi", kind: .wifi, isBuiltInWifi: true,
                          isOnline: true, isDefaultRoute: true),
            NetworkSource(id: "en7", displayName: "USB Wi-Fi", kind: .wifi, isOnline: true),
        ]
        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        await controller.turnOn()
        XCTAssertEqual(controller.status, .on)
        XCTAssertEqual(platform.helperRequests.first?.primaryInterface, "en7")
        XCTAssertEqual(platform.helperRequests.first?.sharingDevice, "en0")
        // A non-built-in source that is itself the sharing radio is never chosen.
        let same = NetworkSource(id: "en0", displayName: "x", kind: .ethernet, isOnline: true)
        XCTAssertFalse(same.isEligibleUplink(forSharingDevice: "en0"))
        XCTAssertNil(MacHotspotController.pickEligibleUplink(sources: [same], sharingDevice: "en0", preferredId: "en0"))
    }

    func testHelperOkWithoutAnInterfaceOrGatewayIsStillUnconfirmed() async {
        for (iface, gateway) in [("", "192.168.2.1"), ("bridge100", ""), (nil, nil)] as [(String?, String?)] {
            let platform = FakeMacPlatform()
            platform.sources = [ethernet()]
            platform.helperHandler = { _ in
                HelperResponse(ok: true, code: "ok", message: "started", sharingInterface: iface, gatewayIP: gateway)
            }
            let controller = MacHotspotController(platform: platform, clock: FakeClock())
            await controller.turnOn()
            XCTAssertEqual(controller.status, .error)
            XCTAssertFalse(controller.wanted)
            XCTAssertEqual(controller.message, MacHotspotController.unconfirmedStartMessage)
            XCTAssertNil(controller.activeSharingInterface)
        }
    }

    func testMeteredUplinkInHeadlessModeRepliesFourWithoutCallingTheHelper() async {
        let platform = FakeMacPlatform()
        platform.sources = [ethernet(metered: true)]
        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        var prompted = false
        controller.confirmMetered = { _ in prompted = true; return true }
        let reply = await controller.runHeadlessCommand(LocalCommandProtocol.cmdOn)
        XCTAssertEqual(reply, LocalCommandProtocol.replyMetered)
        XCTAssertEqual(CliCommand.exitCode(forReply: reply), CliExit.meteredConsentRequired)
        XCTAssertFalse(prompted, "headless mode must never prompt")
        XCTAssertTrue(platform.helperRequests.isEmpty)
        // The interactive settings come back afterwards.
        XCTAssertTrue(controller.interactive)
        XCTAssertNotNil(controller.confirmMetered)
        let unknown = await controller.runHeadlessCommand(99)
        XCTAssertEqual(unknown, LocalCommandProtocol.replyFailed)
    }

    func testAutoOffCountsWallClockTimeAcrossSleep() async {
        let platform = FakeMacPlatform()
        platform.sources = [ethernet()]
        let clock = FakeClock()
        let controller = MacHotspotController(platform: platform, clock: clock)
        controller.setAutoOffMinutes(30)
        await controller.turnOn()
        XCTAssertTrue(controller.autoOffActive)
        await controller.poll()
        // Asleep: wall time moves 31 minutes, monotonic time barely moves.
        clock.advance(monotonicMs: 1_000, utcMs: 31 * 60_000)
        await controller.poll()
        XCTAssertEqual(controller.status, .off)
        XCTAssertEqual(platform.helperRequests.last?.action, .stop)
        XCTAssertTrue(platform.logs.contains(MacHotspotController.autoOffLogMessage))
        // An unsupported duration falls back to off.
        controller.setAutoOffMinutes(45)
        XCTAssertEqual(controller.autoOffMinutes, 0)
    }

    func testNewDeviceAlertsIgnoreMacFormattingAndResetPerSession() async {
        let platform = FakeMacPlatform()
        platform.sources = [ethernet()]
        let controller = MacHotspotController(platform: platform, clock: FakeClock())
        controller.setWatchClients(true)
        var alerts: [Int] = []
        controller.onNewDevicesJoined = { alerts.append($0) }
        platform.clients = [ClientDevice(hostName: "a", ipAddress: "192.168.2.2", macAddress: "aa:bb:cc:dd:ee:01")]
        await controller.turnOn()
        await controller.poll()
        XCTAssertEqual(alerts, [], "devices present at start are the baseline")
        platform.clients.append(ClientDevice(hostName: "b", ipAddress: "192.168.2.3", macAddress: "AA-BB-CC-DD-EE-02"))
        platform.clients.append(ClientDevice(hostName: "a2", ipAddress: "192.168.2.4", macAddress: "AABBCCDDEE01"))
        platform.tetherInfo = TetherInfo(state: .on, sharingInterface: "bridge100", gatewayIP: "192.168.2.1")
        await controller.poll()
        XCTAssertEqual(alerts, [1])
        await controller.poll()
        XCTAssertEqual(alerts, [1])
        await controller.turnOff()
        await controller.turnOn()
        await controller.poll()
        XCTAssertEqual(alerts, [1], "a new session starts a new baseline")
    }

    // MARK: CLI

    func testCliParseAndExitCodesCoverZeroThroughSix() {
        XCTAssertEqual(CliCommand.parse([]), .gui)
        XCTAssertEqual(CliCommand.parse(["--MENUBAR"]), .tray)
        XCTAssertEqual(CliCommand.parse(["--On"]), .on)
        for bad in [["--on", "--off"], ["--json"], ["--qr"], [""], ["on"], ["--admin", "x"],
                    Array(repeating: "--on", count: CliCommand.maxArgs + 1)] {
            XCTAssertEqual(CliCommand.parse(bad), .invalid, "\(bad)")
        }
        XCTAssertEqual([CliExit.ok, CliExit.error, CliExit.invalidArgs, CliExit.off,
                        CliExit.meteredConsentRequired, CliExit.busyOrElevated, CliExit.failed],
                       Array(0...6).map(Int32.init))
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyOk), 0)
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyBusy), 5)
        XCTAssertEqual(CliCommand.exitCode(forReply: 200), 6)
        XCTAssertEqual(CliCommand.statusExitCode(for: .off), 3)
        XCTAssertEqual(CliCommand.statusExitCode(for: .checking), 1)
        XCTAssertEqual(CliCommand.formatStatus(status: .checking, clients: -1, maxClients: 0),
                       "state=unknown clients=0 max=8")
        XCTAssertEqual(CliCommand.errorMessage(forReply: 6, fallbackReason: ""), "The hotspot command failed.")
    }

    // MARK: Redaction and ZIP

    func testRedactorMatchesTheRustCoreVectors() {
        XCTAssertEqual(SupportRedactor.redact("key=hunter2hunter22", secrets: ["hunter2", "hunter22", "hunter2hunter22"]),
                       "key=[password]")
        XCTAssertEqual(SupportRedactor.redact("join CafeNet with CafeNet-pass", networkNames: ["CafeNet"],
                                              passphrase: "CafeNet-pass"),
                       "join [network name] with [password]")
        XCTAssertEqual(SupportRedactor.redact("Home-5G then Home", networkNames: ["Home", "Home-5G"], passphrase: ""),
                       "[network name] then [network name]")
        XCTAssertEqual(SupportRedactor.redact("x#!net!#y net network", networkNames: ["#!net!#", "net"], passphrase: ""),
                       "x[network name]y [network name] network")
        for (text, expected) in [
            ("mac 00:1A:2b:3C:4d:5E end", "mac [MAC address] end"),
            ("mac 001a2b3c4d5e end", "mac [MAC address] end"),
            ("took 12:34:56.789", "took 12:34:56.789"),
            ("build 10.0.19041.1", "build 10.0.19041.1"),
            ("version 192.168.0.1", "version 192.168.0.1"),
            ("id 001a2b3c4d5e6f", "id 001a2b3c4d5e6f"),
            ("gw 10.42.0.1/24", "gw [IPv4 address]/24"),
            ("dns 2001:db8::53 ok", "dns [IPv6 address] ok"),
            ("bad 999.1.1.1", "bad 999.1.1.1"),
        ] {
            XCTAssertEqual(SupportRedactor.redact(text, secrets: []), expected, text)
        }
    }

    private func u16(_ d: [UInt8], _ at: Int) -> Int { Int(d[at]) | Int(d[at + 1]) << 8 }
    private func u32(_ d: [UInt8], _ at: Int) -> UInt32 {
        UInt32(d[at]) | UInt32(d[at + 1]) << 8 | UInt32(d[at + 2]) << 16 | UInt32(d[at + 3]) << 24
    }

    func testStoredZipCentralDirectoryPointsAtMatchingLocalHeaders() {
        XCTAssertEqual(StoredZipWriter.crc32(Data()), 0)
        let entries = [
            StoredZipWriter.Entry(name: "a.txt", data: Data("hello".utf8)),
            StoredZipWriter.Entry(name: "empty.txt", data: Data()),
            StoredZipWriter.Entry(name: "caf\u{E9}.txt", data: Data([0, 255, 10, 13])),
        ]
        let zip = [UInt8](StoredZipWriter.buildArchive(entries: entries,
                                                       date: Date(timeIntervalSince1970: 1_700_000_000)))
        let eocd = zip.count - 22
        XCTAssertEqual(u32(zip, eocd), 0x0605_4B50)
        XCTAssertEqual(u16(zip, eocd + 10), 3)
        let cdSize = Int(u32(zip, eocd + 12))
        let cdOffset = Int(u32(zip, eocd + 16))
        XCTAssertEqual(cdOffset + cdSize, eocd)
        var at = cdOffset
        for entry in entries {
            XCTAssertEqual(u32(zip, at), 0x0201_4B50)
            XCTAssertEqual(u16(zip, at + 10), 0, "stored")
            let crc = u32(zip, at + 16)
            let size = Int(u32(zip, at + 20))
            let nameLen = u16(zip, at + 28)
            let extraLen = u16(zip, at + 30)
            let commentLen = u16(zip, at + 32)
            let local = Int(u32(zip, at + 42))
            XCTAssertEqual(Array(zip[(at + 46)..<(at + 46 + nameLen)]), Array(entry.name.utf8))
            XCTAssertEqual(u32(zip, local), 0x0403_4B50)
            XCTAssertEqual(u32(zip, local + 14), crc)
            let dataAt = local + 30 + u16(zip, local + 26) + u16(zip, local + 28)
            XCTAssertEqual(Data(zip[dataAt..<(dataAt + size)]), entry.data)
            XCTAssertEqual(StoredZipWriter.crc32(entry.data), crc)
            at += 46 + nameLen + extraLen + commentLen
        }
        XCTAssertEqual(at, eocd)
    }
}
