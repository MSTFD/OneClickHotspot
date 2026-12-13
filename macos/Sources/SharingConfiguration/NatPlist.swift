import Foundation

public enum NatPlistError: Error, Equatable, CustomStringConvertible {
    case invalidRoot
    case invalidNatSection
    case serializationFailed(String)

    public var description: String {
        switch self {
        case .invalidRoot:
            return "com.apple.nat.plist root is not a dictionary."
        case .invalidNatSection:
            return "com.apple.nat.plist NAT section is malformed."
        case .serializationFailed(let detail):
            return "Failed to serialize com.apple.nat.plist: \(detail)"
        }
    }
}

public struct NatAirPortConfig: Equatable, Sendable {
    public var enabled: Bool
    public var networkName: String
    public var channel: Int
    public var securityType: String
    public var keychainRef: String?

    public init(
        enabled: Bool = true,
        networkName: String = "",
        channel: Int = 11,
        securityType: String = WifiSecurityType.wpa2.natPlistValue,
        keychainRef: String? = nil
    ) {
        self.enabled = enabled
        self.networkName = networkName
        self.channel = channel
        self.securityType = securityType
        self.keychainRef = keychainRef
    }
}

public struct NatConfiguration: Equatable, Sendable {
    public var enabled: Bool
    public var primaryInterface: String?
    public var primaryService: String?
    public var sharingDevices: [String]
    public var airPort: NatAirPortConfig?
    public var natSubnetStart: String?
    public var natSubnetEnd: String?
    public var natSubnetMask: String?

    public init(
        enabled: Bool = false,
        primaryInterface: String? = nil,
        primaryService: String? = nil,
        sharingDevices: [String] = [],
        airPort: NatAirPortConfig? = nil,
        natSubnetStart: String? = nil,
        natSubnetEnd: String? = nil,
        natSubnetMask: String? = nil
    ) {
        self.enabled = enabled
        self.primaryInterface = primaryInterface
        self.primaryService = primaryService
        self.sharingDevices = sharingDevices
        self.airPort = airPort
        self.natSubnetStart = natSubnetStart
        self.natSubnetEnd = natSubnetEnd
        self.natSubnetMask = natSubnetMask
    }
}

public enum NatPlist {
    public static func parse(data: Data) throws -> NatConfiguration {
        let obj = try PropertyListSerialization.propertyList(
            from: data,
            options: [],
            format: nil
        )
        guard let root = obj as? [String: Any] else {
            throw NatPlistError.invalidRoot
        }
        guard let nat = root["NAT"] as? [String: Any] else {
            if root["NAT"] != nil {
                throw NatPlistError.invalidNatSection
            }
            return NatConfiguration()
        }

        let enabled = parseBool(nat["Enabled"])
        let primaryInterface = parsePrimaryInterface(nat["PrimaryInterface"])
        let primaryService = nat["PrimaryService"] as? String
        let sharingDevices = (nat["SharingDevices"] as? [String]) ?? []

        var airPortConfig: NatAirPortConfig?
        if let airPort = nat["AirPort"] as? [String: Any] {
            let apEnabled = parseBool(airPort["Enabled"])
            let networkName = (airPort["NetworkName"] as? String) ?? ""
            let channel = parseInt(airPort["Channel"]) ?? 11
            let securityType = (airPort["SecurityType"] as? String) ?? WifiSecurityType.wpa2.natPlistValue
            let keychainRef = (airPort["NetworkPasswordKeychainRef"] as? String)
                ?? (airPort["KeychainRef"] as? String)
            airPortConfig = NatAirPortConfig(
                enabled: apEnabled,
                networkName: networkName,
                channel: channel,
                securityType: securityType,
                keychainRef: keychainRef
            )
        }

        return NatConfiguration(
            enabled: enabled,
            primaryInterface: primaryInterface,
            primaryService: primaryService,
            sharingDevices: sharingDevices,
            airPort: airPortConfig,
            natSubnetStart: nat["SharingNetworkNumberStart"] as? String,
            natSubnetEnd: nat["SharingNetworkNumberEnd"] as? String,
            natSubnetMask: nat["SharingNetworkMask"] as? String
        )
    }

    public static func serialize(
        _ config: NatConfiguration,
        format: PropertyListSerialization.PropertyListFormat = .xml
    ) throws -> Data {
        try updating(
            existingData: nil,
            enabled: config.enabled,
            primaryInterface: config.primaryInterface,
            sharingDevices: config.sharingDevices,
            ssid: config.airPort?.networkName,
            channel: config.airPort?.channel,
            securityType: config.airPort?.securityType,
            airPortEnabled: config.airPort?.enabled,
            keychainRef: config.airPort?.keychainRef,
            format: format
        )
    }

    /// Updates an existing `com.apple.nat.plist` (XML or binary) while preserving untouched keys.
    /// Never writes a plaintext Wi-Fi password into the plist.
    public static func updating(
        existingData: Data?,
        enabled: Bool? = nil,
        primaryInterface: String? = nil,
        sharingDevices: [String]? = nil,
        ssid: String? = nil,
        channel: Int? = nil,
        securityType: String? = nil,
        airPortEnabled: Bool? = nil,
        keychainRef: String? = nil,
        format: PropertyListSerialization.PropertyListFormat = .xml
    ) throws -> Data {
        var root: [String: Any] = [:]
        if let existingData, !existingData.isEmpty {
            let decoded = try PropertyListSerialization.propertyList(
                from: existingData,
                options: [],
                format: nil
            )
            guard let dict = decoded as? [String: Any] else {
                throw NatPlistError.invalidRoot
            }
            root = dict
        }

        var nat: [String: Any]
        if let existingNat = root["NAT"] {
            guard let existingDict = existingNat as? [String: Any] else {
                throw NatPlistError.invalidNatSection
            }
            nat = existingDict
        } else {
            nat = [:]
        }

        if let enabled {
            nat["Enabled"] = enabled ? 1 : 0
        }
        if let primaryInterface {
            nat["PrimaryInterface"] = ["Device": primaryInterface]
        }
        if let sharingDevices {
            var unique: [String] = []
            for dev in sharingDevices where !dev.isEmpty && !unique.contains(dev) {
                unique.append(dev)
            }
            nat["SharingDevices"] = unique
        }

        var airPort = (nat["AirPort"] as? [String: Any]) ?? [:]
        // Strip any legacy plaintext password key if present.
        airPort.removeValue(forKey: "NetworkPassword")
        airPort.removeValue(forKey: "Password")

        if let airPortEnabled {
            airPort["Enabled"] = airPortEnabled ? 1 : 0
        } else if enabled != nil && airPort["Enabled"] == nil {
            airPort["Enabled"] = (enabled == true) ? 1 : 0
        }
        if let ssid {
            airPort["NetworkName"] = ssid
        }
        if let channel {
            airPort["Channel"] = channel
        }
        if let securityType {
            airPort["SecurityType"] = securityType
        }
        if let keychainRef {
            airPort["NetworkPasswordKeychainRef"] = keychainRef
        }
        if !airPort.isEmpty {
            nat["AirPort"] = airPort
        }

        root["NAT"] = nat
        do {
            return try PropertyListSerialization.data(
                fromPropertyList: root,
                format: format,
                options: 0
            )
        } catch {
            throw NatPlistError.serializationFailed(error.localizedDescription)
        }
    }

    /// Repairs a missing, corrupted, or inconsistent `com.apple.nat.plist` into a clean disabled state.
    public static func repair(
        existingData: Data?,
        defaultSharingDevice: String = "en0",
        format: PropertyListSerialization.PropertyListFormat = .xml
    ) throws -> Data {
        let parsed = existingData.flatMap { try? parse(data: $0) }
        let ssid = parsed?.airPort?.networkName ?? ""
        let channel = (parsed?.airPort?.channel).flatMap { $0 > 0 ? $0 : nil } ?? 11
        let security = parsed?.airPort?.securityType ?? WifiSecurityType.wpa2.natPlistValue
        let keychainRef = parsed?.airPort?.keychainRef

        let cleanDevices: [String]
        if let existing = parsed?.sharingDevices.filter({ SharingValidator.isValidInterfaceName($0) }),
           !existing.isEmpty {
            cleanDevices = Array(NSOrderedSet(array: existing).compactMap { $0 as? String })
        } else {
            cleanDevices = [defaultSharingDevice]
        }

        let cleanPrimary = parsed?.primaryInterface.flatMap {
            SharingValidator.isValidInterfaceName($0) && !cleanDevices.contains($0) ? $0 : nil
        }

        var airPort: [String: Any] = [
            "Enabled": 0,
            "Channel": channel,
            "SecurityType": security,
        ]
        if !ssid.isEmpty {
            airPort["NetworkName"] = ssid
        }
        if let keychainRef, !keychainRef.isEmpty {
            airPort["NetworkPasswordKeychainRef"] = keychainRef
        }

        var nat: [String: Any] = [
            "Enabled": 0,
            "SharingDevices": cleanDevices,
            "AirPort": airPort,
        ]
        if let cleanPrimary {
            nat["PrimaryInterface"] = ["Device": cleanPrimary]
        }

        let root: [String: Any] = ["NAT": nat]
        do {
            return try PropertyListSerialization.data(
                fromPropertyList: root,
                format: format,
                options: 0
            )
        } catch {
            throw NatPlistError.serializationFailed(error.localizedDescription)
        }
    }

    private static func parseBool(_ raw: Any?) -> Bool {
        if let b = raw as? Bool { return b }
        if let n = raw as? NSNumber { return n.intValue != 0 }
        if let s = raw as? String {
            let lower = s.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            return lower == "1" || lower == "true" || lower == "yes"
        }
        return false
    }

    private static func parseInt(_ raw: Any?) -> Int? {
        if let i = raw as? Int { return i }
        if let n = raw as? NSNumber { return n.intValue }
        if let s = raw as? String { return Int(s.trimmingCharacters(in: .whitespacesAndNewlines)) }
        return nil
    }

    private static func parsePrimaryInterface(_ raw: Any?) -> String? {
        if let str = raw as? String {
            let trimmed = str.trimmingCharacters(in: .whitespacesAndNewlines)
            return trimmed.isEmpty ? nil : trimmed
        }
        if let dict = raw as? [String: Any] {
            if let device = dict["Device"] as? String, !device.isEmpty {
                return device
            }
            if let name = dict["Name"] as? String, !name.isEmpty {
                return name
            }
        }
        return nil
    }
}

public struct DhcpLease: Equatable, Sendable {
    public let name: String
    public let ipAddress: String
    public let macAddress: String
    public let leaseExpiry: UInt64?

    public init(name: String, ipAddress: String, macAddress: String, leaseExpiry: UInt64? = nil) {
        self.name = name
        self.ipAddress = ipAddress
        self.macAddress = macAddress
        self.leaseExpiry = leaseExpiry
    }
}

public enum DhcpLeasesParser {
    /// Parses macOS `/var/db/dhcpd_leases` blocks and sanitizes untrusted client hostnames.
    public static func parse(_ content: String) -> [DhcpLease] {
        var leases: [DhcpLease] = []
        var inBlock = false
        var name = ""
        var ipAddress = ""
        var macAddress: String?
        var leaseExpiry: UInt64?

        for rawLine in content.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            if line == "{" {
                inBlock = true
                name = ""
                ipAddress = ""
                macAddress = nil
                leaseExpiry = nil
                continue
            }
            if line == "}" {
                if inBlock, !ipAddress.isEmpty, let mac = macAddress {
                    let sanitizedName = SharingValidator.sanitizeDisplayName(name)
                    leases.append(DhcpLease(
                        name: sanitizedName,
                        ipAddress: ipAddress,
                        macAddress: mac,
                        leaseExpiry: leaseExpiry
                    ))
                }
                inBlock = false
                continue
            }
            guard inBlock, let eq = line.firstIndex(of: "=") else { continue }
            let key = String(line[..<eq]).trimmingCharacters(in: .whitespaces)
            let value = String(line[line.index(after: eq)...]).trimmingCharacters(in: .whitespaces)
            switch key {
            case "name":
                name = value
            case "ip_address":
                if isValidIPv4(value) {
                    ipAddress = value
                }
            case "hw_address":
                // Format on macOS is typically `1,aa:bb:cc:dd:ee:ff` (htype,mac).
                let macPart = value.split(separator: ",").last.map(String.init) ?? value
                macAddress = SharingValidator.canonicalMac(macPart)
            case "lease":
                if value.lowercased().hasPrefix("0x") {
                    leaseExpiry = UInt64(value.dropFirst(2), radix: 16)
                } else {
                    leaseExpiry = UInt64(value)
                }
            default:
                break
            }
        }
        return leases
    }

    private static func isValidIPv4(_ value: String) -> Bool {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return false }
        return parts.allSatisfy { part in
            guard let num = Int(part), num >= 0, num <= 255 else { return false }
            return !part.isEmpty && part.allSatisfy({ $0.isASCII && $0.isNumber })
        }
    }
}

public struct ArpEntry: Equatable, Sendable {
    public let hostName: String
    public let ipAddress: String
    public let macAddress: String
    public let interfaceName: String

    public init(hostName: String, ipAddress: String, macAddress: String, interfaceName: String) {
        self.hostName = hostName
        self.ipAddress = ipAddress
        self.macAddress = macAddress
        self.interfaceName = interfaceName
    }
}

public enum ArpParser {
    /// Parses macOS `arp -an` output, optionally filtering to a specific sharing interface (e.g. `bridge100`).
    /// Handles non-zero-padded macOS hex octets (`1:2:3:4:5:6`), skips `(incomplete)`, and sanitizes hostnames.
    public static func parse(_ output: String, interfaceFilter: String? = nil) -> [ArpEntry] {
        var entries: [ArpEntry] = []
        for rawLine in output.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !line.isEmpty else { continue }
            guard let openParen = line.firstIndex(of: "("),
                  let closeParen = line[openParen...].firstIndex(of: ")"),
                  openParen < closeParen else {
                continue
            }

            let rawHost = String(line[..<openParen]).trimmingCharacters(in: .whitespaces)
            let ip = String(line[line.index(after: openParen)..<closeParen])
            guard isValidIPv4(ip) else { continue }

            let remainder = String(line[line.index(after: closeParen)...])
            let tokens = remainder.split(whereSeparator: { $0.isWhitespace }).map(String.init)
            guard let atIdx = tokens.firstIndex(of: "at"), atIdx + 1 < tokens.count else {
                continue
            }
            let rawMac = tokens[atIdx + 1]
            if rawMac.lowercased() == "(incomplete)" {
                continue
            }
            guard let mac = SharingValidator.canonicalMac(rawMac) else {
                continue
            }
            guard let onIdx = tokens.firstIndex(of: "on"), onIdx + 1 < tokens.count else {
                continue
            }
            let iface = tokens[onIdx + 1]
            if let filter = interfaceFilter, !filter.isEmpty, iface != filter {
                continue
            }

            let sanitizedHost = rawHost == "?" ? "" : SharingValidator.sanitizeDisplayName(rawHost)
            entries.append(ArpEntry(
                hostName: sanitizedHost,
                ipAddress: ip,
                macAddress: mac,
                interfaceName: iface
            ))
        }
        return entries
    }

    private static func isValidIPv4(_ value: String) -> Bool {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return false }
        return parts.allSatisfy { part in
            guard let num = Int(part), num >= 0, num <= 255 else { return false }
            return !part.isEmpty && part.allSatisfy({ $0.isASCII && $0.isNumber })
        }
    }
}
