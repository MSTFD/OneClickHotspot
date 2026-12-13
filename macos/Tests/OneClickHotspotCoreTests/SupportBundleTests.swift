import Foundation
import OneClickHotspotCore
import XCTest

final class SupportBundleTests: XCTestCase {
    func testRedactorMatchesRustAndWindowsRules() {
        let sample = """
        One Click Hotspot version 1.3.8.0 at 12:34:56
        Password inside word: preSecretPass123post
        Networks: HomeWiFi and HomeWiFi-5G and HomeWiFiExtended and [Cafe!]
        MACs: aa:bb:cc:dd:ee:ff 11-22-33-44-55-66 0123.4567.89ab deadbeef1234
        GUID suffix kept: 12345678-1234-1234-1234-abcdef012345
        IPs: 192.168.2.10 fe80::1%en0 2001:db8:85a3::8a2e:370:7334
        """

        let redacted = SupportRedactor.redact(
            sample,
            networkNames: ["HomeWiFi", "HomeWiFi-5G", "[Cafe!]"],
            passphrase: "SecretPass123"
        )

        XCTAssertTrue(redacted.contains("version 1.3.8.0"))
        XCTAssertTrue(redacted.contains("12:34:56"))
        XCTAssertTrue(redacted.contains("pre[password]post"))
        XCTAssertFalse(redacted.contains("SecretPass123"))

        // Longest-first + boundary check: HomeWiFi-5G and HomeWiFi redacted, HomeWiFiExtended kept!
        XCTAssertTrue(redacted.contains("Networks: [network name] and [network name] and HomeWiFiExtended and [network name]"))
        XCTAssertTrue(redacted.contains("MACs: [MAC address] [MAC address] [MAC address] [MAC address]"))
        XCTAssertTrue(redacted.contains("12345678-1234-1234-1234-abcdef012345"))
        XCTAssertTrue(redacted.contains("IPs: [IPv4 address] [IPv6 address] [IPv6 address]"))
        XCTAssertFalse(redacted.contains("192.168.2.10"))
        XCTAssertFalse(redacted.contains("fe80::1"))
    }

    func testCrc32StandardVectorAndStoredZipStructure() {
        // IEEE 802.3 CRC32("123456789") == 0xCBF43926
        XCTAssertEqual(StoredZipWriter.crc32(Data("123456789".utf8)), 0xCBF43926)

        let zip = StoredZipWriter.buildArchive(entries: [
            StoredZipWriter.Entry(name: "about.txt", data: Data("hello".utf8)),
            StoredZipWriter.Entry(name: "diagnostics.txt", data: Data("world".utf8)),
        ])

        // Starts with local file header PK\x03\x04
        XCTAssertEqual(Array(zip.prefix(4)), [0x50, 0x4B, 0x03, 0x04])
        // Ends with EOCD PK\x05\x06 at zip.count - 22
        let eocdOffset = zip.count - 22
        XCTAssertEqual(Array(zip[eocdOffset..<(eocdOffset + 4)]), [0x50, 0x4B, 0x05, 0x06])
        // Entry count in EOCD (offset + 8 and + 10) == 2
        XCTAssertEqual(zip[eocdOffset + 8], 2)
        XCTAssertEqual(zip[eocdOffset + 10], 2)
    }

    func testSupportBundleWriterRedactsLogsAndRefusesSymlink() throws {
        let tempDir = (NSTemporaryDirectory() as NSString)
            .appendingPathComponent("och-bundle-\(UUID().uuidString.prefix(8))")
        let logDir = (tempDir as NSString).appendingPathComponent("logs")
        try FileManager.default.createDirectory(atPath: logDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: tempDir) }

        let platform = FakeMacPlatform(logDirectoryPath: logDir)
        platform.accessPoint = AccessPointConfig(
            ssid: "SecretCafeWiFi",
            passphrase: "my-secret-passphrase"
        )
        SupportLogger.append(
            directory: logDir,
            message: "Client 192.168.2.9 aa:bb:cc:dd:ee:ff on SecretCafeWiFi with my-secret-passphrase"
        )

        let checks = [
            DiagnosticCheck(
                id: "test",
                name: "Test Check",
                verdict: .warn,
                detail: "Saw SecretCafeWiFi at 192.168.2.1 with my-secret-passphrase"
            )
        ]

        let bundlePath = (tempDir as NSString).appendingPathComponent("support.zip")
        try SupportBundleWriter.writeBundle(to: bundlePath, platform: platform, checks: checks)

        let zipData = try Data(contentsOf: URL(fileURLWithPath: bundlePath))
        let zipAscii = String(decoding: zipData, as: UTF8.self)
        XCTAssertTrue(zipAscii.contains("about.txt"))
        XCTAssertTrue(zipAscii.contains("diagnostics.txt"))
        XCTAssertTrue(zipAscii.contains("OneClickHotspot.log"))
        XCTAssertTrue(zipAscii.contains("THIRD-PARTY-NOTICES.txt"))
        XCTAssertFalse(zipAscii.contains("my-secret-passphrase"))
        XCTAssertFalse(zipAscii.contains("SecretCafeWiFi"))
        XCTAssertFalse(zipAscii.contains("192.168.2.9"))
        XCTAssertFalse(zipAscii.contains("aa:bb:cc:dd:ee:ff"))

        // Verify symlink destination is refused.
        let linkPath = (tempDir as NSString).appendingPathComponent("link.zip")
        try FileManager.default.createSymbolicLink(atPath: linkPath, withDestinationPath: bundlePath)
        XCTAssertThrowsError(
            try SupportBundleWriter.writeBundle(to: linkPath, platform: platform, checks: checks)
        ) { err in
            XCTAssertEqual(err as? SupportBundleError, .symlinkDestination)
        }
    }
}
