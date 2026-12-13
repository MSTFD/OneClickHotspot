import CHotspotCore
import Foundation
import Darwin
import Security

public enum HotspotCoreBridge {
    public enum Failure: Error, Equatable { case native(Int32), random(OSStatus) }

    public static func abiVersion() -> UInt32 { oh_abi_version() }

    private typealias Bytes = UnsafePointer<UInt8>?
    private static func input<T>(_ value: String, _ body: (Bytes, UInt32) throws -> T) rethrows -> T {
        var bytes = Array(value.utf8)
        defer { bytes.withUnsafeMutableBytes { raw in
            if let p = raw.baseAddress { _ = memset_s(p, raw.count, 0, raw.count) }
        } }
        return try bytes.withUnsafeBufferPointer { try body($0.baseAddress, UInt32(clamping: $0.count)) }
    }

    public static func validate(ssid: String, passphrase: String) -> Int32 {
        input(ssid) { s, n in input(passphrase) { p, m in oh_validate(s, n, p, m) } }
    }

    private static func string(capacity: Int, _ fill: (UnsafeMutablePointer<UInt8>, UInt32) -> Int32) throws -> String {
        var bytes = Data(count: capacity)
        defer { bytes.resetBytes(in: 0..<capacity) }
        let length = bytes.withUnsafeMutableBytes { (buffer: UnsafeMutableRawBufferPointer) in
            fill(buffer.bindMemory(to: UInt8.self).baseAddress!, UInt32(capacity))
        }
        guard length >= 0, length <= capacity else { throw Failure.native(length) }
        return String(decoding: bytes.prefix(Int(length)), as: UTF8.self)
    }

    public static func wifiPayload(ssid: String, passphrase: String, sae: Bool) throws -> String {
        try string(capacity: 2 * 2048 + 32) { out, cap in
            input(ssid) { s, n in input(passphrase) { p, m in
                oh_wifi_payload(s, n, p, m, sae ? 1 : 0, out, cap)
            } }
        }
    }

    private static func render(_ pixels: Int, _ fill: (UInt32, UnsafeMutablePointer<UInt8>, UInt32) -> Int32)
        throws -> (side: Int, bgra: Data) {
        guard (1...4096).contains(pixels) else { throw Failure.native(-87) }
        let edge = max(pixels, 61)
        let capacity = 4 * edge * edge
        let memory = UnsafeMutableRawPointer.allocate(byteCount: capacity, alignment: 4)
        let side = Int(fill(UInt32(pixels), memory.bindMemory(to: UInt8.self, capacity: capacity), UInt32(capacity)))
        // Keep the allocation live through CGDataProvider, and erase it on the last release.
        let data = Data(bytesNoCopy: memory, count: side > 0 && side <= edge ? side * side * 4 : capacity,
                        deallocator: .custom { pointer, _ in
            _ = memset_s(pointer, capacity, 0, capacity)
            pointer.deallocate()
        })
        guard side > 0, side <= edge else { throw Failure.native(Int32(side)) }
        return (side, data)
    }

    public static func renderQrBgra(payload: Data, pixels: Int) throws -> (side: Int, bgra: Data) {
        try render(pixels) { size, out, cap in
            payload.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
                oh_qr_render(raw.bindMemory(to: UInt8.self).baseAddress, UInt32(clamping: raw.count), size, out, cap)
            }
        }
    }

    public static func renderWifiQrBgra(ssid: String, passphrase: String, sae: Bool, pixels: Int)
        throws -> (side: Int, bgra: Data) {
        try render(pixels) { size, out, cap in
            input(ssid) { s, n in input(passphrase) { p, m in
                oh_wifi_qr_render(s, n, p, m, sae ? 1 : 0, size, out, cap)
            } }
        }
    }

    public static func cidrOverlaps(cidr: String, gateway: String) throws -> Bool {
        let result = input(cidr) { c, n in input(gateway) { g, m in oh_overlaps(c, n, g, m) } }
        guard result >= 0 else { throw Failure.native(result) }
        return result == 1
    }

    public static func pickBestSource(flags: [UInt32]) -> Int? {
        let index = flags.withUnsafeBufferPointer { oh_pick_source($0.baseAddress, UInt32(clamping: $0.count)) }
        return index >= 0 ? Int(index) : nil
    }

    public static func bandOf(kilohertz: UInt32) -> Int { Int(oh_band_of(kilohertz)) }
    public static func probeDnsGateway(_ gateway: String, timeoutMs: UInt32) -> Int {
        input(gateway) { Int(oh_dns_probe($0, $1, timeoutMs)) }
    }

    public static func generatePassword() throws -> String {
        while true {
            var entropy = Data(count: 16)
            defer { entropy.resetBytes(in: 0..<16) }
            let status = entropy.withUnsafeMutableBytes { (buffer: UnsafeMutableRawBufferPointer) in
                SecRandomCopyBytes(kSecRandomDefault, 16, buffer.baseAddress!)
            }
            guard status == errSecSuccess else { throw Failure.random(status) }
            do {
                return try string(capacity: 19) { out, cap in
                    entropy.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
                        oh_generate_password(raw.bindMemory(to: UInt8.self).baseAddress, 16, out, cap)
                    }
                }
            } catch Failure.native(-2) { continue }
        }
    }

    public static func sanitizeDisplayName(_ value: String) -> String {
        (try? string(capacity: 192) { out, cap in
            input(value) { oh_sanitize_name($0, $1, out, cap) }
        }) ?? ""
    }
}
