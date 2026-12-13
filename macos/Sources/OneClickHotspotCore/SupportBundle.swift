import Darwin
import Foundation
import SharingConfiguration

public enum SupportLogConstants {
    public static let logName = "OneClickHotspot.log"
    public static let oldLogName = "OneClickHotspot.1.log"
    public static let logLimitBytes: Int64 = 512 * 1024
    public static let maxExportLogBytes: Int64 = logLimitBytes + 8192

    public static func defaultLogDirectory() -> String {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        return (home as NSString).appendingPathComponent("Library/Logs/OneClickHotspot")
    }
}

/// Safe rotating logger (`OneClickHotspot.log` + `OneClickHotspot.1.log`, 512 KB cap).
/// Refuses symlinks via `lstat` and opens with `O_NOFOLLOW`. Never logs credentials.
public enum SupportLogger {
    private static let lock = NSLock()

    public static func isSymlink(_ path: String) -> Bool {
        var st = stat()
        guard lstat(path, &st) == 0 else { return false }
        return (st.st_mode & S_IFMT) == S_IFLNK
    }

    public static func append(directory: String, message: String, date: Date = Date()) {
        guard !directory.isEmpty else { return }
        lock.withLock {
            let fm = FileManager.default
            if isSymlink(directory) { return }
            do {
                try fm.createDirectory(
                    atPath: directory,
                    withIntermediateDirectories: true,
                    attributes: [.posixPermissions: 0o700]
                )
            } catch {
                return
            }
            if isSymlink(directory) { return }

            let logPath = (directory as NSString).appendingPathComponent(SupportLogConstants.logName)
            let oldPath = (directory as NSString).appendingPathComponent(SupportLogConstants.oldLogName)
            if isSymlink(logPath) || isSymlink(oldPath) { return }

            var st = stat()
            if lstat(logPath, &st) == 0 {
                if (st.st_mode & S_IFMT) != S_IFREG { return }
                if Int64(st.st_size) >= SupportLogConstants.logLimitBytes {
                    _ = unlink(oldPath)
                    _ = rename(logPath, oldPath)
                }
            }

            let fd = open(logPath, O_WRONLY | O_CREAT | O_APPEND | O_NOFOLLOW, 0o600)
            guard fd >= 0 else { return }
            defer { close(fd) }

            let sanitized = message.replacingOccurrences(of: "\r", with: " ")
                .replacingOccurrences(of: "\n", with: " ")
            let line = "\(formatTimestamp(date))  \(sanitized)\n"
            let bytes = Array(line.utf8)
            bytes.withUnsafeBytes { raw in
                guard let base = raw.baseAddress else { return }
                var written = 0
                while written < raw.count {
                    let n = write(fd, base.advanced(by: written), raw.count - written)
                    if n <= 0 { break }
                    written += n
                }
            }
        }
    }

    public static func readSafeSnapshot(directory: String, fileName: String) -> Data? {
        guard !directory.isEmpty, !isSymlink(directory) else { return nil }
        let path = (directory as NSString).appendingPathComponent(fileName)
        guard !isSymlink(path) else { return nil }

        let fd = open(path, O_RDONLY | O_NOFOLLOW)
        guard fd >= 0 else { return nil }
        defer { close(fd) }

        var st = stat()
        guard fstat(fd, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG else { return nil }
        let size = Int64(st.st_size)
        guard size >= 0, size <= SupportLogConstants.maxExportLogBytes else { return nil }
        if size == 0 { return Data() }

        var buffer = Data(count: Int(size))
        var total = 0
        let ok = buffer.withUnsafeMutableBytes { raw -> Bool in
            guard let base = raw.baseAddress else { return false }
            while total < Int(size) {
                let n = read(fd, base.advanced(by: total), Int(size) - total)
                if n <= 0 { break }
                total += n
            }
            return total == Int(size)
        }
        return ok ? buffer : nil
    }

    private static func formatTimestamp(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone.current
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss"
        return formatter.string(from: date)
    }
}

/// Complete Swift port of `Support.Redact` / `native/src/support.rs` (`redact_support_text_with_names`).
/// ABI 4 has no `oh_redact_text` C export, so redaction lives here with full parity.
public enum SupportRedactor {
    /// Replaces untyped secrets longest-first (exact, case-sensitive, even inside words),
    /// then redacts MAC, IPv4, and IPv6 addresses.
    public static func redact(_ text: String, secrets: [String]) -> String {
        var result = text
        for secret in longestFirst(secrets) {
            result = result.replacingOccurrences(of: secret, with: "[password]")
        }
        return redactAddresses(result)
    }

    /// Parity with `Support.Redact` and `redact_support_text_with_names`:
    /// 1. Literal passphrase -> `[password]`
    /// 2. Distinct network names longest-first (UTF-16 unit count), checking word boundaries only on word edges
    /// 3. MAC (`:` / `-` / `.` / bare 12-hex), IPv4 (preserving `version x.y.z.w`), IPv6 (preserving times)
    public static func redact(_ text: String, networkNames: [String], passphrase: String) -> String {
        var result = passphrase.isEmpty
            ? text
            : text.replacingOccurrences(of: passphrase, with: "[password]")

        for name in longestFirst(networkNames) {
            guard result.contains(name) else { continue }
            let nameScalars = Array(name.unicodeScalars)
            guard let first = nameScalars.first, let last = nameScalars.last else { continue }
            let checkLeft = isNameEdge(first)
            let checkRight = isNameEdge(last)
            result = replaceMatches(in: result, replacement: "[network name]") { scalars, index in
                guard matchesPrefix(scalars, at: index, pattern: nameScalars) else { return nil }
                if checkLeft && index > 0 && isWord(scalars[index - 1]) {
                    return nil
                }
                let after = index + nameScalars.count
                if checkRight && after < scalars.count && isWord(scalars[after]) {
                    return nil
                }
                return nameScalars.count
            }
        }
        return redactAddresses(result)
    }

    private static func longestFirst(_ values: [String]) -> [String] {
        var seen = Set<String>()
        var unique: [String] = []
        for value in values where !value.isEmpty {
            if seen.insert(value).inserted {
                unique.append(value)
            }
        }
        return unique.sorted { lhs, rhs in
            let lCount = lhs.utf16.count
            let rCount = rhs.utf16.count
            if lCount != rCount { return lCount > rCount }
            return false
        }
    }

    private static func redactAddresses(_ text: String) -> String {
        let afterMac = replaceMatches(in: text, replacement: "[MAC address]", matchLengthAt: macLength)
        let afterV4 = replaceMatches(in: afterMac, replacement: "[IPv4 address]", matchLengthAt: ipv4Length)
        return replaceMatches(in: afterV4, replacement: "[IPv6 address]", matchLengthAt: ipv6Length)
    }

    private static func replaceMatches(
        in text: String,
        replacement: String,
        matchLengthAt: ([UnicodeScalar], Int) -> Int?
    ) -> String {
        let scalars = Array(text.unicodeScalars)
        guard !scalars.isEmpty else { return text }

        var output = String.UnicodeScalarView()
        let replacementScalars = replacement.unicodeScalars
        var copied = 0
        var i = 0
        while i < scalars.count {
            if i >= copied, let len = matchLengthAt(scalars, i), len > 0 {
                output.append(contentsOf: scalars[copied..<i])
                output.append(contentsOf: replacementScalars)
                copied = i + len
                i = copied
            } else {
                i += 1
            }
        }
        if copied == 0 {
            return text
        }
        output.append(contentsOf: scalars[copied..<scalars.count])
        return String(output)
    }

    private static func matchesPrefix(
        _ scalars: [UnicodeScalar],
        at index: Int,
        pattern: [UnicodeScalar]
    ) -> Bool {
        guard index + pattern.count <= scalars.count else { return false }
        for offset in 0..<pattern.count {
            if scalars[index + offset] != pattern[offset] {
                return false
            }
        }
        return true
    }

    private static func isAsciiDigit(_ s: UnicodeScalar) -> Bool {
        s.value >= 0x30 && s.value <= 0x39
    }

    private static func isAsciiHex(_ s: UnicodeScalar) -> Bool {
        isAsciiDigit(s)
            || (s.value >= 0x41 && s.value <= 0x46)
            || (s.value >= 0x61 && s.value <= 0x66)
    }

    private static func isDecimalDigit(_ s: UnicodeScalar) -> Bool {
        if s.isASCII { return isAsciiDigit(s) }
        return s.properties.generalCategory == .decimalNumber
    }

    private static func isNameEdge(_ s: UnicodeScalar) -> Bool {
        if s == "_" { return true }
        if s.isASCII {
            return isAsciiDigit(s)
                || (s.value >= 0x41 && s.value <= 0x5A)
                || (s.value >= 0x61 && s.value <= 0x7A)
        }
        switch s.properties.generalCategory {
        case .uppercaseLetter, .lowercaseLetter, .titlecaseLetter, .modifierLetter, .otherLetter,
             .decimalNumber:
            return true
        default:
            return false
        }
    }

    private static func isWord(_ s: UnicodeScalar) -> Bool {
        if isNameEdge(s) { return true }
        if s.isASCII { return false }
        switch s.properties.generalCategory {
        case .nonspacingMark, .connectorPunctuation:
            return true
        default:
            return false
        }
    }

    private static func isBoundaryWord(_ s: UnicodeScalar) -> Bool {
        s.value == 0x200C || s.value == 0x200D || isWord(s)
    }

    private static func macLength(_ scalars: [UnicodeScalar], _ start: Int) -> Int? {
        guard isAsciiHex(scalars[start]) else { return nil }
        if start > 0 && isBoundaryWord(scalars[start - 1]) {
            return nil
        }
        guard start + 12 <= scalars.count else { return nil }

        let len: Int
        let group: Int
        let separators: [UnicodeScalar]
        let third = scalars[start + 2]
        if third == ":" || third == "-" {
            len = 17
            group = 2
            separators = [":", "-"]
        } else if start + 4 < scalars.count && scalars[start + 4] == "." {
            len = 14
            group = 4
            separators = ["."]
        } else if start == 0 || scalars[start - 1] != "-" {
            len = 12
            group = 12
            separators = []
        } else {
            return nil
        }

        guard start + len <= scalars.count else { return nil }
        if start + len < scalars.count && isBoundaryWord(scalars[start + len]) {
            return nil
        }
        for offset in 0..<len {
            let s = scalars[start + offset]
            if offset % (group + 1) == group {
                if !separators.contains(s) { return nil }
            } else {
                if !isAsciiHex(s) { return nil }
            }
        }
        return len
    }

    private static let versionPrefix: [UnicodeScalar] = Array("version ".unicodeScalars)

    private static func endsWithVersion(_ scalars: [UnicodeScalar], before index: Int) -> Bool {
        guard index >= versionPrefix.count else { return false }
        let base = index - versionPrefix.count
        for i in 0..<versionPrefix.count {
            if scalars[base + i] != versionPrefix[i] { return false }
        }
        return true
    }

    private static func ipv4Length(_ scalars: [UnicodeScalar], _ start: Int) -> Int? {
        guard isDecimalDigit(scalars[start]) else { return nil }
        if endsWithVersion(scalars, before: start) { return nil }
        if start > 0 && isBoundaryWord(scalars[start - 1]) { return nil }

        var pos = start
        for part in 0..<4 {
            if part != 0 {
                guard pos < scalars.count && scalars[pos] == "." else { return nil }
                pos += 1
            }
            guard pos < scalars.count && isDecimalDigit(scalars[pos]) else { return nil }
            let first = scalars[pos]
            pos += 1
            if pos < scalars.count && isDecimalDigit(scalars[pos]) {
                let second = scalars[pos]
                pos += 1
                if pos < scalars.count && isDecimalDigit(scalars[pos]) {
                    let third = scalars[pos]
                    let validThree = (first == "1")
                        || (first == "2" && second.value >= 0x30 && second.value <= 0x34)
                        || (first == "2" && second == "5" && third.value >= 0x30 && third.value <= 0x35)
                    guard validThree else { return nil }
                    pos += 1
                }
            }
        }
        if pos < scalars.count && isBoundaryWord(scalars[pos]) {
            return nil
        }
        return pos - start
    }

    private static func ipv6Length(_ scalars: [UnicodeScalar], _ start: Int) -> Int? {
        let isBlocked: (UnicodeScalar) -> Bool = { $0 == ":" || isWord($0) }
        let first = scalars[start]
        guard first == ":" || isAsciiHex(first) else { return nil }
        if start > 0 && isBlocked(scalars[start - 1]) { return nil }

        var colons = 0
        var digits = 0
        var len = 0
        var hasDoubleColon = false
        var prevColon = false

        while start + len < scalars.count {
            let s = scalars[start + len]
            if s == ":" {
                if prevColon { hasDoubleColon = true }
                prevColon = true
                colons += 1
                digits = 0
            } else if isAsciiHex(s) {
                prevColon = false
                digits += 1
            } else {
                break
            }
            if colons > 7 || digits > 4 {
                return nil
            }
            len += 1
        }

        if colons < 3 && !hasDoubleColon {
            return nil
        }
        if start + len < scalars.count && isBlocked(scalars[start + len]) {
            return nil
        }

        if start + len < scalars.count && scalars[start + len] == "%" {
            var scopeLen = 0
            while start + len + 1 + scopeLen < scalars.count && isWord(scalars[start + len + 1 + scopeLen]) {
                scopeLen += 1
            }
            let afterScope = start + len + 1 + scopeLen
            if scopeLen > 0 && (afterScope >= scalars.count || scalars[afterScope] != ":") {
                len += 1 + scopeLen
            }
        }
        return len
    }
}

/// Pure-Swift uncompressed (method 0 / Stored) ZIP archive writer with accurate IEEE 802.3 CRC32.
public struct StoredZipWriter {
    public struct Entry {
        public let name: String
        public let data: Data

        public init(name: String, data: Data) {
            self.name = name
            self.data = data
        }
    }

    private static let crcTable: [UInt32] = {
        var table = [UInt32](repeating: 0, count: 256)
        for i in 0..<256 {
            var c = UInt32(i)
            for _ in 0..<8 {
                if (c & 1) != 0 {
                    c = 0xEDB88320 ^ (c >> 1)
                } else {
                    c >>= 1
                }
            }
            table[i] = c
        }
        return table
    }()

    public static func crc32(_ data: Data) -> UInt32 {
        var crc: UInt32 = 0xFFFFFFFF
        for byte in data {
            let idx = Int((crc ^ UInt32(byte)) & 0xFF)
            crc = crcTable[idx] ^ (crc >> 8)
        }
        return crc ^ 0xFFFFFFFF
    }

    public static func buildArchive(entries: [Entry], date: Date = Date()) -> Data {
        var archive = Data()
        var centralDirectory = Data()
        let (dosTime, dosDate) = dosTimestamp(for: date)

        for entry in entries {
            let nameBytes = Data(entry.name.utf8)
            let crc = crc32(entry.data)
            let size = UInt32(clamping: entry.data.count)
            let localHeaderOffset = UInt32(clamping: archive.count)

            // Local file header (30 bytes + name)
            appendUInt32(&archive, 0x04034B50)
            appendUInt16(&archive, 20)         // version needed to extract (2.0)
            appendUInt16(&archive, 0x0800)     // UTF-8 filename flag
            appendUInt16(&archive, 0)          // compression method: stored (0)
            appendUInt16(&archive, dosTime)
            appendUInt16(&archive, dosDate)
            appendUInt32(&archive, crc)
            appendUInt32(&archive, size)       // compressed size
            appendUInt32(&archive, size)       // uncompressed size
            appendUInt16(&archive, UInt16(clamping: nameBytes.count))
            appendUInt16(&archive, 0)          // extra field length
            archive.append(nameBytes)
            archive.append(entry.data)

            // Central directory header (46 bytes + name)
            appendUInt32(&centralDirectory, 0x02014B50)
            appendUInt16(&centralDirectory, 0x0314) // version made by: Unix (3), spec 2.0
            appendUInt16(&centralDirectory, 20)     // version needed
            appendUInt16(&centralDirectory, 0x0800) // UTF-8 filename flag
            appendUInt16(&centralDirectory, 0)      // method: stored
            appendUInt16(&centralDirectory, dosTime)
            appendUInt16(&centralDirectory, dosDate)
            appendUInt32(&centralDirectory, crc)
            appendUInt32(&centralDirectory, size)
            appendUInt32(&centralDirectory, size)
            appendUInt16(&centralDirectory, UInt16(clamping: nameBytes.count))
            appendUInt16(&centralDirectory, 0)      // extra field length
            appendUInt16(&centralDirectory, 0)      // file comment length
            appendUInt16(&centralDirectory, 0)      // disk number start
            appendUInt16(&centralDirectory, 0)      // internal file attributes
            appendUInt32(&centralDirectory, 0o100644 << 16) // external attributes (rw-r--r--)
            appendUInt32(&centralDirectory, localHeaderOffset)
            centralDirectory.append(nameBytes)
        }

        let centralOffset = UInt32(clamping: archive.count)
        let centralSize = UInt32(clamping: centralDirectory.count)
        archive.append(centralDirectory)

        // End of central directory record (22 bytes)
        appendUInt32(&archive, 0x06054B50)
        appendUInt16(&archive, 0) // disk number
        appendUInt16(&archive, 0) // disk where CD starts
        appendUInt16(&archive, UInt16(clamping: entries.count))
        appendUInt16(&archive, UInt16(clamping: entries.count))
        appendUInt32(&archive, centralSize)
        appendUInt32(&archive, centralOffset)
        appendUInt16(&archive, 0) // comment length

        return archive
    }

    private static func appendUInt16(_ data: inout Data, _ value: UInt16) {
        var le = value.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    private static func appendUInt32(_ data: inout Data, _ value: UInt32) {
        var le = value.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    private static func dosTimestamp(for date: Date) -> (UInt16, UInt16) {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(secondsFromGMT: 0) ?? .current
        let c = cal.dateComponents([.year, .month, .day, .hour, .minute, .second], from: date)
        let year = max(1980, min(2107, c.year ?? 2026))
        let month = max(1, min(12, c.month ?? 1))
        let day = max(1, min(31, c.day ?? 1))
        let hour = max(0, min(23, c.hour ?? 0))
        let minute = max(0, min(59, c.minute ?? 0))
        let second = max(0, min(59, c.second ?? 0))
        let time = UInt16((hour << 11) | (minute << 5) | (second / 2))
        let dosDate = UInt16(((year - 1980) << 9) | (month << 5) | day)
        return (time, dosDate)
    }
}

public enum SupportBundleError: Error, Equatable, CustomStringConvertible {
    case symlinkDestination
    case directoryDestination
    case writeFailed(String)

    public var description: String {
        switch self {
        case .symlinkDestination:
            return "Refusing to write support bundle through a symbolic link."
        case .directoryDestination:
            return "Destination path is a directory."
        case .writeFailed(let detail):
            return "Failed to write support bundle: \(detail)"
        }
    }
}

public enum SupportBundleWriter {
    public static let thirdPartyNotices: String = """
    One Click Hotspot \(SharingConstants.appVersion) (macOS) - Third-Party Notices

    qrcodegen 1.8.0
    QR Code generator library (Rust)
    Copyright (c) Project Nayuki. (MIT License)
    https://www.nayuki.io/page/qr-code-generator-library

    Permission is hereby granted, free of charge, to any person obtaining a copy of
    this software and associated documentation files (the "Software"), to deal in
    the Software without restriction, including without limitation the rights to
    use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
    the Software, and to permit persons to whom the Software is furnished to do so,
    subject to the following conditions:
    - The above copyright notice and this permission notice shall be included in
      all copies or substantial portions of the Software.
    - The Software is provided "as is", without warranty of any kind, express or
      implied, including but not limited to the warranties of merchantability,
      fitness for a particular purpose and noninfringement.

    Rust Standard Library
    Dual-licensed under Apache-2.0 OR MIT.
    Copyright (c) The Rust Project Developers.
    """

    public static func aboutText(platform: MacPlatform) -> String {
        let role = platform.isRoot ? "root" : "standard user"
        return "One Click Hotspot version \(SharingConstants.appVersion) on \(platform.osDescription), \(role)\n"
    }

    public static func writeBundle(
        to destinationPath: String,
        platform: MacPlatform,
        checks: [DiagnosticCheck],
        extraNetworkNames: [String] = []
    ) throws {
        let normalizedDest = URL(fileURLWithPath: destinationPath).standardizedFileURL.path
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: normalizedDest, isDirectory: &isDir), isDir.boolValue {
            throw SupportBundleError.directoryDestination
        }
        if SupportLogger.isSymlink(normalizedDest) {
            throw SupportBundleError.symlinkDestination
        }

        let directory = (normalizedDest as NSString).deletingLastPathComponent
        if directory.isEmpty || SupportLogger.isSymlink(directory) {
            throw SupportBundleError.symlinkDestination
        }

        let ap = platform.readAccessPointConfig()
        let radio = platform.readWifiRadio()
        var names = extraNetworkNames
        if !ap.ssid.isEmpty { names.append(ap.ssid) }
        if let radioSsid = radio.ssid, !radioSsid.isEmpty { names.append(radioSsid) }
        for src in platform.listNetworkSources() where src.kind == .wifi || src.kind == .cellular {
            names.append(src.displayName)
        }

        let about = SupportRedactor.redact(
            aboutText(platform: platform),
            networkNames: names,
            passphrase: ap.passphrase
        )
        let diagnosticsRaw = checks.map { check in
            var lines = ["\(check.verdict.label): \(check.name)", check.detail]
            if let action = check.actionTitle {
                lines.append("Action offered: \(action)")
            }
            return lines.joined(separator: "\n")
        }.joined(separator: "\n\n")
        let diagnostics = SupportRedactor.redact(
            diagnosticsRaw,
            networkNames: names,
            passphrase: ap.passphrase
        )

        var entries: [StoredZipWriter.Entry] = [
            StoredZipWriter.Entry(name: "about.txt", data: Data(about.utf8)),
            StoredZipWriter.Entry(name: "diagnostics.txt", data: Data(diagnostics.utf8)),
            StoredZipWriter.Entry(name: "THIRD-PARTY-NOTICES.txt", data: Data(thirdPartyNotices.utf8)),
        ]

        for logName in [SupportLogConstants.oldLogName, SupportLogConstants.logName] {
            if let raw = SupportLogger.readSafeSnapshot(
                directory: platform.logDirectoryPath,
                fileName: logName
            ) {
                let text = String(decoding: raw, as: UTF8.self)
                let redacted = SupportRedactor.redact(
                    text,
                    networkNames: names,
                    passphrase: ap.passphrase
                )
                entries.append(StoredZipWriter.Entry(name: logName, data: Data(redacted.utf8)))
            }
        }

        let zipData = StoredZipWriter.buildArchive(entries: entries)
        let tempName = ".OneClickHotspot-\(UUID().uuidString).tmp"
        let tempPath = (directory as NSString).appendingPathComponent(tempName)
        var fd = open(tempPath, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o600)
        guard fd >= 0 else {
            throw SupportBundleError.writeFailed("errno \(errno)")
        }

        var committed = false
        defer {
            if fd >= 0 {
                close(fd)
            }
            if !committed {
                _ = unlink(tempPath)
            }
        }

        try zipData.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return }
            var written = 0
            while written < raw.count {
                let n = write(fd, base.advanced(by: written), raw.count - written)
                if n <= 0 {
                    throw SupportBundleError.writeFailed("short write errno \(errno)")
                }
                written += n
            }
        }
        _ = fsync(fd)
        close(fd)
        fd = -1

        if SupportLogger.isSymlink(normalizedDest) {
            throw SupportBundleError.symlinkDestination
        }
        if rename(tempPath, normalizedDest) != 0 {
            throw SupportBundleError.writeFailed("rename errno \(errno)")
        }
        committed = true
    }
}
