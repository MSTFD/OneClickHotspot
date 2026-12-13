import Foundation
import OneClickHotspotCore
import XCTest

final class HotspotCoreBridgeTests: XCTestCase {
    func testAbiVersionIs4() {
        XCTAssertEqual(HotspotCoreBridge.abiVersion(), 4)
    }

    func testCredentialValidation() {
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "OfficeMac", passphrase: "correct-horse-battery"), 0)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "", passphrase: "correct-horse-battery"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "   ", passphrase: "correct-horse-battery"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "Bad\u{202E}Ssid", passphrase: "correct-horse-battery"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: String(repeating: "a", count: 33), passphrase: "validpass"), 1)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "ValidSsid", passphrase: "short"), 2)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "ValidSsid", passphrase: "nonascii-ééé"), 2)
        // SSID error takes precedence over passphrase error.
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "", passphrase: "short"), 1)
    }

    func testWifiPayloadEscapingAndSaeMode() throws {
        let wpa = try HotspotCoreBridge.wifiPayload(
            ssid: "My;Net:1",
            passphrase: "a\\b,c\"d99",
            sae: false
        )
        XCTAssertEqual(wpa, "WIFI:T:WPA;S:My\\;Net\\:1;P:a\\\\b\\,c\\\"d99;;")

        let sae = try HotspotCoreBridge.wifiPayload(
            ssid: "MacAP",
            passphrase: "abcd-efgh-jkmn-pqrs",
            sae: true
        )
        XCTAssertEqual(sae, "WIFI:T:SAE;S:MacAP;P:abcd-efgh-jkmn-pqrs;;")
    }

    func testQrRenderingDimensionsAndQuietZone() throws {
        let (side, bgra) = try HotspotCoreBridge.renderWifiQrBgra(
            ssid: "MacHotspot",
            passphrase: "abcd-efgh-jkmn-pqrs",
            sae: false,
            pixels: 200
        )
        XCTAssertGreaterThan(side, 0)
        XCTAssertEqual(bgra.count, side * side * 4)
        // Top-left corner is in the 4-module white opaque border (BGRA = 255,255,255,255).
        XCTAssertEqual(Array(bgra.prefix(4)), [255, 255, 255, 255])

        let (rawSide, rawBgra) = try HotspotCoreBridge.renderQrBgra(
            payload: Data("WIFI:T:WPA;S:Test;P:12345678;;".utf8),
            pixels: 120
        )
        XCTAssertGreaterThan(rawSide, 0)
        XCTAssertEqual(rawBgra.count, rawSide * rawSide * 4)
    }

    func testCidrOverlapAndBandAndSourceSelection() throws {
        XCTAssertTrue(try HotspotCoreBridge.cidrOverlaps(cidr: "192.168.2.50/24", gateway: "192.168.2.1"))
        XCTAssertTrue(try HotspotCoreBridge.cidrOverlaps(cidr: "192.168.0.0/16", gateway: "192.168.2.1"))
        XCTAssertFalse(try HotspotCoreBridge.cidrOverlaps(cidr: "10.0.0.1/24", gateway: "192.168.2.1"))
        XCTAssertThrowsError(try HotspotCoreBridge.cidrOverlaps(cidr: "not-a-cidr", gateway: "192.168.2.1"))

        XCTAssertEqual(HotspotCoreBridge.bandOf(kilohertz: 2_462_000), 24)
        XCTAssertEqual(HotspotCoreBridge.bandOf(kilohertz: 5_180_000), 5)
        XCTAssertEqual(HotspotCoreBridge.bandOf(kilohertz: 6_115_000), 6)
        XCTAssertEqual(HotspotCoreBridge.bandOf(kilohertz: 900_000), 0)

        // Flags: 1 online, 2 physical, 4 default, 8 user choice
        XCTAssertNil(HotspotCoreBridge.pickBestSource(flags: [2, 4, 8]))
        XCTAssertEqual(HotspotCoreBridge.pickBestSource(flags: [1 | 4, 1 | 2, 1 | 8]), 2)
        XCTAssertEqual(HotspotCoreBridge.pickBestSource(flags: [1 | 2, 1 | 2]), 0)
    }

    func testPasswordGenerationAndSanitizeName() throws {
        let generated = try HotspotCoreBridge.generatePassword()
        XCTAssertEqual(generated.count, 19)
        XCTAssertEqual(HotspotCoreBridge.validate(ssid: "MacAP", passphrase: generated), 0)
        let forbidden = CharacterSet(charactersIn: "01iloILO")
        XCTAssertNil(generated.rangeOfCharacter(from: forbidden))

        let clean = HotspotCoreBridge.sanitizeDisplayName("  Alice's\u{202E}\t iPhone\n  15  ")
        XCTAssertEqual(clean, "Alice's iPhone 15")
    }
}
