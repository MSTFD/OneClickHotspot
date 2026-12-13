import Foundation
import SharingConfiguration
import XCTest

final class SharingConfigurationTests: XCTestCase {
    func testNatPlistRoundTripPreservesUnknownKeysAndStripsPlaintextPassword() throws {
        let initial: [String: Any] = [
            "NAT": [
                "Enabled": 0,
                "PrimaryInterface": ["Device": "en5"],
                "SharingDevices": ["en0"],
                "CustomAppleKey": "keep-me",
                "AirPort": [
                    "Enabled": 0,
                    "NetworkName": "OldName",
                    "Channel": 6,
                    "SecurityType": "WPA2 PSK",
                    "NetworkPassword": "should-be-stripped",
                ],
            ]
        ]
        let initialData = try PropertyListSerialization.data(
            fromPropertyList: initial,
            format: .xml,
            options: 0
        )

        let updatedData = try NatPlist.updating(
            existingData: initialData,
            enabled: true,
            primaryInterface: "en7",
            sharingDevices: ["en0", "en0"],
            ssid: "StudioMac",
            channel: 36,
            securityType: WifiSecurityType.wpa2Wpa3.natPlistValue,
            airPortEnabled: true,
            keychainRef: SharingConstants.keychainService,
            format: .binary
        )

        let parsed = try NatPlist.parse(data: updatedData)
        XCTAssertTrue(parsed.enabled)
        XCTAssertEqual(parsed.primaryInterface, "en7")
        XCTAssertEqual(parsed.sharingDevices, ["en0"])
        XCTAssertEqual(parsed.airPort?.enabled, true)
        XCTAssertEqual(parsed.airPort?.networkName, "StudioMac")
        XCTAssertEqual(parsed.airPort?.channel, 36)
        XCTAssertEqual(parsed.airPort?.securityType, "WPA2/WPA3 Personal")
        XCTAssertEqual(parsed.airPort?.keychainRef, SharingConstants.keychainService)

        // Verify untouched Apple key survived and legacy plaintext key was removed.
        let rawRoot = try XCTUnwrap(
            PropertyListSerialization.propertyList(from: updatedData, options: [], format: nil) as? [String: Any]
        )
        let rawNat = try XCTUnwrap(rawRoot["NAT"] as? [String: Any])
        XCTAssertEqual(rawNat["CustomAppleKey"] as? String, "keep-me")
        let rawAirPort = try XCTUnwrap(rawNat["AirPort"] as? [String: Any])
        XCTAssertNil(rawAirPort["NetworkPassword"])
    }

    func testNatPlistRepairFixesSingleRadioConflict() throws {
        let broken = try NatPlist.updating(
            existingData: nil,
            enabled: true,
            primaryInterface: "en0",
            sharingDevices: ["en0"],
            ssid: "ConflictNet",
            channel: 11,
            securityType: "WPA2 PSK"
        )
        let repaired = try NatPlist.repair(existingData: broken)
        let parsed = try NatPlist.parse(data: repaired)
        XCTAssertFalse(parsed.enabled)
        XCTAssertNil(parsed.primaryInterface)
        XCTAssertEqual(parsed.sharingDevices, ["en0"])
        XCTAssertEqual(parsed.airPort?.enabled, false)
        XCTAssertEqual(parsed.airPort?.networkName, "ConflictNet")
    }

    func testDhcpLeasesParserSanitizesHostnamesAndCanonicalizesMac() {
        let sample = """
        {
            name=Bob's\u{202E}\t iPad
            ip_address=192.168.2.2
            hw_address=1,aa:bb:cc:dd:ee:f
            identifier=1,aa:bb:cc:dd:ee:0f
            lease=0x65d1a2b3
        }
        {
            name=BrokenEntry
            ip_address=999.1.2.3
            hw_address=1,11:22:33:44:55:66
        }
        {
            name=Pixel-8
            ip_address=192.168.2.3
            hw_address=1,11:22:33:44:55:66
            lease=1700000000
        }
        """

        let leases = DhcpLeasesParser.parse(sample)
        XCTAssertEqual(leases.count, 2)
        XCTAssertEqual(leases[0].name, "Bob's iPad")
        XCTAssertEqual(leases[0].ipAddress, "192.168.2.2")
        XCTAssertEqual(leases[0].macAddress, "AA:BB:CC:DD:EE:0F")
        XCTAssertEqual(leases[0].leaseExpiry, 0x65d1a2b3)

        XCTAssertEqual(leases[1].name, "Pixel-8")
        XCTAssertEqual(leases[1].ipAddress, "192.168.2.3")
        XCTAssertEqual(leases[1].macAddress, "11:22:33:44:55:66")
        XCTAssertEqual(leases[1].leaseExpiry, 1700000000)
    }

    func testArpParserHandlesShortMacOctetsAndFiltersBridge() {
        let arpOutput = """
        ? (192.168.2.2) at 1:2:3:a:b:c on bridge100 ifscope [ethernet]
        phone.local (192.168.2.3) at aa:bb:cc:dd:ee:ff on bridge100 ifscope [ethernet]
        ? (192.168.2.4) at (incomplete) on bridge100 ifscope [ethernet]
        router.lan (10.0.0.1) at 00:11:22:33:44:55 on en5 ifscope [ethernet]
        """

        let entries = ArpParser.parse(arpOutput, interfaceFilter: "bridge100")
        XCTAssertEqual(entries.count, 2)
        XCTAssertEqual(entries[0].hostName, "")
        XCTAssertEqual(entries[0].ipAddress, "192.168.2.2")
        XCTAssertEqual(entries[0].macAddress, "01:02:03:0A:0B:0C")
        XCTAssertEqual(entries[0].interfaceName, "bridge100")

        XCTAssertEqual(entries[1].hostName, "phone.local")
        XCTAssertEqual(entries[1].ipAddress, "192.168.2.3")
        XCTAssertEqual(entries[1].macAddress, "AA:BB:CC:DD:EE:FF")
    }

    func testHelperProtocolJsonAndMemoryScrub() throws {
        let req = HelperRequest(
            action: .start,
            primaryInterface: "en5",
            sharingDevice: "en0",
            ssid: "MacAP",
            passphrase: "abcd-efgh-jkmn-pqrs",
            channel: 11,
            securityType: .wpa2
        )
        var encoded = try JSONEncoder().encode(req)
        let decoded = try JSONDecoder().decode(HelperRequest.self, from: encoded)
        XCTAssertEqual(decoded, req)

        MemoryScrub.zero(&encoded)
        XCTAssertTrue(encoded.isEmpty)

        var secretBytes: [UInt8] = Array("super-secret".utf8)
        MemoryScrub.zero(&secretBytes)
        XCTAssertTrue(secretBytes.isEmpty)
    }
}
