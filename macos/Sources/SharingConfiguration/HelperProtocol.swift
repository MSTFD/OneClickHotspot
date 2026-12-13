import CHotspotCore
import Darwin
import Foundation

public enum SharingConstants {
    public static let appVersion = "1.3.8"
    public static let bundleIdentifier = "io.github.slowcooker648.OneClickHotspot"
    public static let keychainService = "io.github.slowcooker648.OneClickHotspot"
    public static let keychainAccount = "InternetSharingPassphrase"
    public static let natPlistPath = "/Library/Preferences/SystemConfiguration/com.apple.nat.plist"
    public static let dhcpLeasesPath = "/var/db/dhcpd_leases"
    public static let internetSharingPlistPath = "/System/Library/LaunchDaemons/com.apple.InternetSharing.plist"
    public static let internetSharingLabels = [
        "com.apple.InternetSharing",
        "com.apple.NetworkSharing",
    ]
    public static let defaultGatewayIP = "192.168.2.1"
    public static let defaultSubnetCidr = "192.168.2.0/24"
    public static let defaultSharingInterface = "bridge100"
    public static let defaultMaxClients = 8
    public static let defaultVerifyTimeoutMs = 10_000
    public static let maxHelperStdinBytes = 16 * 1024
}

public enum HelperAction: String, Codable, CaseIterable, Sendable {
    case start
    case stop
    case configure
    case repairNat = "repair-nat"
}

public enum WifiSecurityType: String, Codable, CaseIterable, Sendable, Equatable {
    case wpa2 = "WPA2"
    case wpa2Wpa3 = "WPA2/WPA3"
    case wpa3 = "WPA3"

    public var natPlistValue: String {
        switch self {
        case .wpa2: return "WPA2 PSK"
        case .wpa2Wpa3: return "WPA2/WPA3 Personal"
        case .wpa3: return "WPA3 Personal"
        }
    }

    public var isSaeOnly: Bool {
        self == .wpa3
    }

    public static func fromNatPlistValue(_ raw: String?) -> WifiSecurityType {
        guard let value = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !value.isEmpty else {
            return .wpa2
        }
        let lower = value.lowercased()
        if lower.contains("wpa2") && lower.contains("wpa3") {
            return .wpa2Wpa3
        }
        if lower.contains("wpa3") || lower.contains("sae") {
            return .wpa3
        }
        return .wpa2
    }
}

public enum WifiBandPreference: String, Codable, CaseIterable, Sendable, Equatable {
    case auto
    case band24 = "2.4 GHz"
    case band5 = "5 GHz"

    public var defaultChannel: Int {
        switch self {
        case .auto: return 11
        case .band24: return 11
        case .band5: return 36
        }
    }

    public static func fromChannel(_ channel: Int) -> WifiBandPreference {
        if channel >= 36 {
            return .band5
        }
        if channel >= 1 && channel <= 14 {
            return .band24
        }
        return .auto
    }
}

public struct HelperRequest: Codable, Sendable, Equatable {
    public var action: HelperAction
    public var primaryInterface: String?
    public var sharingDevice: String?
    public var ssid: String?
    public var passphrase: String?
    public var channel: Int?
    public var securityType: WifiSecurityType?
    public var keychainRef: String?
    public var expectedBridgeInterface: String?
    public var verifyTimeoutMs: Int?

    public init(
        action: HelperAction,
        primaryInterface: String? = nil,
        sharingDevice: String? = nil,
        ssid: String? = nil,
        passphrase: String? = nil,
        channel: Int? = nil,
        securityType: WifiSecurityType? = nil,
        keychainRef: String? = nil,
        expectedBridgeInterface: String? = SharingConstants.defaultSharingInterface,
        verifyTimeoutMs: Int? = SharingConstants.defaultVerifyTimeoutMs
    ) {
        self.action = action
        self.primaryInterface = primaryInterface
        self.sharingDevice = sharingDevice
        self.ssid = ssid
        self.passphrase = passphrase
        self.channel = channel
        self.securityType = securityType
        self.keychainRef = keychainRef
        self.expectedBridgeInterface = expectedBridgeInterface
        self.verifyTimeoutMs = verifyTimeoutMs
    }
}

public struct HelperResponse: Codable, Sendable, Equatable {
    public var ok: Bool
    public var code: String
    public var message: String
    public var activeLabel: String?
    public var sharingInterface: String?
    public var gatewayIP: String?

    public init(
        ok: Bool,
        code: String,
        message: String,
        activeLabel: String? = nil,
        sharingInterface: String? = nil,
        gatewayIP: String? = nil
    ) {
        self.ok = ok
        self.code = code
        self.message = message
        self.activeLabel = activeLabel
        self.sharingInterface = sharingInterface
        self.gatewayIP = gatewayIP
    }
}

public enum MemoryScrub {
    public static func zero(_ bytes: inout [UInt8]) {
        bytes.withUnsafeMutableBytes { raw in
            if let base = raw.baseAddress, raw.count > 0 {
                _ = memset_s(base, raw.count, 0, raw.count)
            }
        }
        bytes.removeAll(keepingCapacity: false)
    }

    public static func zero(_ data: inout Data) {
        data.withUnsafeMutableBytes { raw in
            if let base = raw.baseAddress, raw.count > 0 {
                _ = memset_s(base, raw.count, 0, raw.count)
            }
        }
        data = Data()
    }
}

public enum SharingValidator {
    /// 0 = valid, 1 = invalid SSID, 2 = invalid passphrase, negative = native ABI error.
    public static func validate(ssid: String, passphrase: String) -> Int32 {
        var ssidBytes = Array(ssid.utf8)
        var passBytes = Array(passphrase.utf8)
        defer {
            MemoryScrub.zero(&ssidBytes)
            MemoryScrub.zero(&passBytes)
        }
        return ssidBytes.withUnsafeBufferPointer { s in
            passBytes.withUnsafeBufferPointer { p in
                oh_validate(
                    s.baseAddress,
                    UInt32(clamping: s.count),
                    p.baseAddress,
                    UInt32(clamping: p.count)
                )
            }
        }
    }

    /// Sanitizes an untrusted hostname/display name via `oh_sanitize_name`.
    public static func sanitizeDisplayName(_ raw: String) -> String {
        var inputBytes = Array(raw.utf8)
        defer { MemoryScrub.zero(&inputBytes) }
        let capacity = 192
        var output = [UInt8](repeating: 0, count: capacity)
        let length = inputBytes.withUnsafeBufferPointer { src in
            output.withUnsafeMutableBufferPointer { dst in
                oh_sanitize_name(
                    src.baseAddress,
                    UInt32(clamping: src.count),
                    dst.baseAddress,
                    UInt32(capacity)
                )
            }
        }
        guard length >= 0, Int(length) <= capacity else {
            return ""
        }
        return String(decoding: output.prefix(Int(length)), as: UTF8.self)
    }

    /// Validates a BSD interface name such as `en0`, `en5`, `bridge100`.
    public static func isValidInterfaceName(_ name: String) -> Bool {
        guard !name.isEmpty, name.count <= 16 else { return false }
        for scalar in name.unicodeScalars {
            let v = scalar.value
            let isAlphaNum = (v >= 0x30 && v <= 0x39)
                || (v >= 0x41 && v <= 0x5A)
                || (v >= 0x61 && v <= 0x7A)
            if !isAlphaNum && scalar != "_" {
                return false
            }
        }
        return true
    }

    /// Canonicalizes MAC strings (including macOS `arp -an` short octets like `1:2:3:4:5:6`).
    /// Returns uppercase colon-separated form (`AA:BB:CC:DD:EE:FF`) or nil if invalid.
    public static func canonicalMac(_ raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }

        if trimmed.contains(":") || trimmed.contains("-") {
            let separator: Character = trimmed.contains(":") ? ":" : "-"
            let parts = trimmed.split(separator: separator, omittingEmptySubsequences: false)
            guard parts.count == 6 else { return nil }
            var octets: [String] = []
            octets.reserveCapacity(6)
            for part in parts {
                guard part.count == 1 || part.count == 2 else { return nil }
                guard part.allSatisfy({ $0.isHexDigit }) else { return nil }
                let padded = part.count == 1 ? "0\(part)" : String(part)
                octets.append(padded.uppercased())
            }
            return octets.joined(separator: ":")
        }

        if trimmed.count == 14 {
            let parts = trimmed.split(separator: ".", omittingEmptySubsequences: false)
            guard parts.count == 3, parts.allSatisfy({ $0.count == 4 && $0.allSatisfy({ $0.isHexDigit }) }) else {
                return nil
            }
            let flat = parts.joined().uppercased()
            return formatBareHexMac(flat)
        }

        if trimmed.count == 12, trimmed.allSatisfy({ $0.isHexDigit }) {
            return formatBareHexMac(trimmed.uppercased())
        }

        return nil
    }

    /// Returns 12-character uppercase hex MAC (without separators) for session-only set membership.
    public static func compactMac(_ raw: String) -> String? {
        canonicalMac(raw)?.replacingOccurrences(of: ":", with: "")
    }

    private static func formatBareHexMac(_ hex12: String) -> String {
        var result: [String] = []
        result.reserveCapacity(6)
        var idx = hex12.startIndex
        for _ in 0..<6 {
            let next = hex12.index(idx, offsetBy: 2)
            result.append(String(hex12[idx..<next]))
            idx = next
        }
        return result.joined(separator: ":")
    }
}
