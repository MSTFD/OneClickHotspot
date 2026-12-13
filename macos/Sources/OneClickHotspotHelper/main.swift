import CHotspotCore
import Darwin
import Foundation
import Security
import SharingConfiguration

private func emitAndExit(_ response: HelperResponse, exitCode: Int32) -> Never {
    let encoder = JSONEncoder()
    if let data = try? encoder.encode(response) {
        FileHandle.standardOutput.write(data)
        FileHandle.standardOutput.write(Data([0x0A]))
    }
    exit(exitCode)
}

private func isSymlink(_ path: String) -> Bool {
    var st = stat()
    guard lstat(path, &st) == 0 else { return false }
    return (st.st_mode & S_IFMT) == S_IFLNK
}

private func parseAllowlistedAction(_ args: [String]) -> HelperAction? {
    // Strictly accept ONLY `--action <verb>`. Zero extra args or credentials allowed on argv.
    guard args.count == 2, args[0] == "--action" else {
        return nil
    }
    return HelperAction(rawValue: args[1])
}

private func readBoundedStdin(maxBytes: Int) -> Data? {
    var result = Data()
    let chunkSize = 4096
    var buf = [UInt8](repeating: 0, count: chunkSize)
    defer { MemoryScrub.zero(&buf) }

    while true {
        let n = read(STDIN_FILENO, &buf, chunkSize)
        if n < 0 {
            if errno == EINTR { continue }
            MemoryScrub.zero(&result)
            return nil
        }
        if n == 0 {
            break
        }
        if result.count + n > maxBytes {
            MemoryScrub.zero(&result)
            return nil
        }
        result.append(buf, count: n)
    }
    return result
}

private func runLaunchctl(_ arguments: [String]) -> (status: Int32, output: String) {
    let proc = Process()
    proc.executableURL = URL(fileURLWithPath: "/bin/launchctl")
    proc.arguments = arguments
    let outPipe = Pipe()
    proc.standardOutput = outPipe
    proc.standardError = outPipe
    do {
        try proc.run()
    } catch {
        return (-1, error.localizedDescription)
    }
    let data = outPipe.fileHandleForReading.readDataToEndOfFile()
    proc.waitUntilExit()
    return (proc.terminationStatus, String(decoding: data, as: UTF8.self))
}

private func storePassphraseInKeychain(_ passphrase: String, service: String) -> OSStatus {
    var secretData = Data(passphrase.utf8)
    defer { MemoryScrub.zero(&secretData) }

    let baseQuery: [CFString: Any] = [
        kSecClass: kSecClassGenericPassword,
        kSecAttrService: service,
        kSecAttrAccount: SharingConstants.keychainAccount,
    ]
    let attrs: [CFString: Any] = [
        kSecValueData: secretData,
        kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
    ]
    let updateStatus = SecItemUpdate(baseQuery as CFDictionary, attrs as CFDictionary)
    if updateStatus == errSecSuccess {
        return errSecSuccess
    }
    if updateStatus == errSecItemNotFound {
        var addQuery = baseQuery
        addQuery[kSecValueData] = secretData
        addQuery[kSecAttrAccessible] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        return SecItemAdd(addQuery as CFDictionary, nil)
    }
    return updateStatus
}

private func atomicWriteNatPlist(_ data: Data, to path: String = SharingConstants.natPlistPath) throws {
    let dir = (path as NSString).deletingLastPathComponent
    if isSymlink(dir) || isSymlink(path) {
        throw NSError(domain: NSPOSIXErrorDomain, code: Int(ELOOP))
    }

    let tempName = ".com.apple.nat.plist.\(getpid()).\(UUID().uuidString).tmp"
    let tempPath = (dir as NSString).appendingPathComponent(tempName)
    var fd = open(tempPath, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o644)
    guard fd >= 0 else {
        throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
    }

    var committed = false
    defer {
        if fd >= 0 { close(fd) }
        if !committed { _ = unlink(tempPath) }
    }

    try data.withUnsafeBytes { raw in
        guard let base = raw.baseAddress else { return }
        var written = 0
        while written < raw.count {
            let n = write(fd, base.advanced(by: written), raw.count - written)
            if n <= 0 {
                throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
            }
            written += n
        }
    }
    _ = fchmod(fd, 0o644)
    _ = fsync(fd)
    close(fd)
    fd = -1

    if isSymlink(path) {
        throw NSError(domain: NSPOSIXErrorDomain, code: Int(ELOOP))
    }
    guard rename(tempPath, path) == 0 else {
        throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
    }
    committed = true
}

private func findSharingInterfaceIPv4(expectedInterface: String) -> (interface: String, gatewayIP: String)? {
    var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
    guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else {
        return nil
    }
    defer { freeifaddrs(ifaddrPtr) }

    var fallback: (String, String)?
    var cursor: UnsafeMutablePointer<ifaddrs>? = first
    while let node = cursor {
        defer { cursor = node.pointee.ifa_next }
        let flags = Int32(node.pointee.ifa_flags)
        guard (flags & IFF_UP) != 0, (flags & IFF_RUNNING) != 0 else { continue }
        guard let addr = node.pointee.ifa_addr, addr.pointee.sa_family == sa_family_t(AF_INET) else {
            continue
        }
        guard let ifaName = node.pointee.ifa_name else { continue }
        let name = String(cString: ifaName)
        var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        var sin = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
        guard inet_ntop(AF_INET, &sin.sin_addr, &ipBuf, socklen_t(INET_ADDRSTRLEN)) != nil else {
            continue
        }
        let ip = String(cString: ipBuf)
        guard !ip.isEmpty, ip != "0.0.0.0", !ip.hasPrefix("169.254.") else { continue }

        if name == expectedInterface {
            return (name, ip)
        }
        if fallback == nil && name.hasPrefix("bridge1") {
            fallback = (name, ip)
        }
    }
    return fallback
}

private func waitForSharingInterface(expectedInterface: String, timeoutMs: Int) -> (interface: String, gatewayIP: String)? {
    let clampedMs = max(1_000, min(20_000, timeoutMs))
    let deadlineNs = DispatchTime.now().uptimeNanoseconds + UInt64(clampedMs) * 1_000_000
    while true {
        if let found = findSharingInterfaceIPv4(expectedInterface: expectedInterface) {
            return found
        }
        if DispatchTime.now().uptimeNanoseconds >= deadlineNs {
            return nil
        }
        usleep(250_000)
    }
}

private func startInternetSharingDaemon() -> String? {
    let plistPath = SharingConstants.internetSharingPlistPath
    for label in SharingConstants.internetSharingLabels {
        let domainTarget = "system/\(label)"
        _ = runLaunchctl(["enable", domainTarget])
        if FileManager.default.fileExists(atPath: plistPath) {
            _ = runLaunchctl(["bootstrap", "system", plistPath])
        }
        let kick = runLaunchctl(["kickstart", "-k", domainTarget])
        if kick.status == 0 {
            return label
        }
        let check = runLaunchctl(["print", domainTarget])
        if check.output.lowercased().contains("state = running") {
            return label
        }
    }

    if FileManager.default.fileExists(atPath: plistPath) {
        let legacy = runLaunchctl(["load", "-w", plistPath])
        if legacy.status == 0 {
            return SharingConstants.internetSharingLabels[0]
        }
    }
    return nil
}

private func stopInternetSharingDaemon() {
    let plistPath = SharingConstants.internetSharingPlistPath
    for label in SharingConstants.internetSharingLabels {
        let domainTarget = "system/\(label)"
        _ = runLaunchctl(["bootout", domainTarget])
        _ = runLaunchctl(["disable", domainTarget])
    }
    if FileManager.default.fileExists(atPath: plistPath) {
        _ = runLaunchctl(["unload", "-w", plistPath])
    }
}

// MARK: - Main Entrypoint

let cliArgs = Array(CommandLine.arguments.dropFirst())
guard let action = parseAllowlistedAction(cliArgs) else {
    emitAndExit(
        HelperResponse(
            ok: false,
            code: "invalid_args",
            message: "Usage: OneClickHotspotHelper --action <start|stop|configure|repair-nat>"
        ),
        exitCode: 2
    )
}

guard var stdinData = readBoundedStdin(maxBytes: SharingConstants.maxHelperStdinBytes) else {
    emitAndExit(
        HelperResponse(
            ok: false,
            code: "invalid_stdin",
            message: "Helper stdin payload exceeded size limit or could not be read."
        ),
        exitCode: 2
    )
}

var request: HelperRequest
if stdinData.isEmpty && (action == .stop || action == .repairNat) {
    request = HelperRequest(action: action)
} else {
    do {
        request = try JSONDecoder().decode(HelperRequest.self, from: stdinData)
    } catch {
        MemoryScrub.zero(&stdinData)
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "invalid_json",
                message: "Helper stdin JSON payload is malformed."
            ),
            exitCode: 2
        )
    }
}
// Scrub raw stdin JSON bytes (which may contain passphrase) immediately after decoding.
MemoryScrub.zero(&stdinData)

guard request.action == action else {
    emitAndExit(
        HelperResponse(
            ok: false,
            code: "action_mismatch",
            message: "CLI --action verb does not match stdin request action."
        ),
        exitCode: 2
    )
}

guard geteuid() == 0 else {
    emitAndExit(
        HelperResponse(
            ok: false,
            code: "not_root",
            message: "Root privileges are required to modify macOS Internet Sharing."
        ),
        exitCode: 1
    )
}

let existingNatData = FileManager.default.contents(atPath: SharingConstants.natPlistPath)

switch action {
case .stop:
    stopInternetSharingDaemon()
    do {
        let updated = try NatPlist.updating(
            existingData: existingNatData,
            enabled: false,
            airPortEnabled: false
        )
        try atomicWriteNatPlist(updated)
        emitAndExit(
            HelperResponse(ok: true, code: "ok", message: "Internet Sharing stopped."),
            exitCode: 0
        )
    } catch {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "nat_write_failed",
                message: "Stopped daemon, but failed to update com.apple.nat.plist: \(error.localizedDescription)"
            ),
            exitCode: 1
        )
    }

case .repairNat:
    stopInternetSharingDaemon()
    do {
        let repaired = try NatPlist.repair(existingData: existingNatData)
        try atomicWriteNatPlist(repaired)
        emitAndExit(
            HelperResponse(ok: true, code: "ok", message: "com.apple.nat.plist repaired and reset to disabled state."),
            exitCode: 0
        )
    } catch {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "repair_failed",
                message: "Could not repair com.apple.nat.plist: \(error.localizedDescription)"
            ),
            exitCode: 1
        )
    }

case .configure:
    guard let ssid = request.ssid, let passphrase = request.passphrase else {
        emitAndExit(
            HelperResponse(ok: false, code: "missing_credentials", message: "SSID and passphrase are required."),
            exitCode: 2
        )
    }
    let validation = SharingValidator.validate(ssid: ssid, passphrase: passphrase)
    guard validation == 0 else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "invalid_credentials",
                message: validation == 1 ? "Invalid SSID." : "Invalid passphrase."
            ),
            exitCode: 2
        )
    }
    if let primary = request.primaryInterface, !SharingValidator.isValidInterfaceName(primary) {
        emitAndExit(
            HelperResponse(ok: false, code: "invalid_interface", message: "Invalid primary interface name."),
            exitCode: 2
        )
    }
    let sharingDev = request.sharingDevice ?? "en0"
    guard SharingValidator.isValidInterfaceName(sharingDev) else {
        emitAndExit(
            HelperResponse(ok: false, code: "invalid_interface", message: "Invalid sharing interface name."),
            exitCode: 2
        )
    }
    if let primary = request.primaryInterface, primary == sharingDev {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "single_radio_conflict",
                message: "Primary uplink and Wi-Fi sharing device cannot be the same interface."
            ),
            exitCode: 2
        )
    }

    let keychainRef = request.keychainRef ?? SharingConstants.keychainService
    let kcStatus = storePassphraseInKeychain(passphrase, service: keychainRef)
    guard kcStatus == errSecSuccess else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "keychain_error",
                message: "Failed to store passphrase in System Keychain (OSStatus \(kcStatus))."
            ),
            exitCode: 1
        )
    }

    do {
        let updated = try NatPlist.updating(
            existingData: existingNatData,
            primaryInterface: request.primaryInterface,
            sharingDevices: [sharingDev],
            ssid: ssid,
            channel: request.channel ?? 11,
            securityType: (request.securityType ?? .wpa2).natPlistValue,
            keychainRef: keychainRef
        )
        try atomicWriteNatPlist(updated)
        emitAndExit(
            HelperResponse(ok: true, code: "ok", message: "Internet Sharing configuration updated."),
            exitCode: 0
        )
    } catch {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "nat_write_failed",
                message: "Failed to write com.apple.nat.plist: \(error.localizedDescription)"
            ),
            exitCode: 1
        )
    }

case .start:
    guard let primary = request.primaryInterface, SharingValidator.isValidInterfaceName(primary) else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "missing_uplink",
                message: "A valid non-Wi-Fi primary uplink interface is required."
            ),
            exitCode: 2
        )
    }
    let sharingDev = request.sharingDevice ?? "en0"
    guard SharingValidator.isValidInterfaceName(sharingDev) else {
        emitAndExit(
            HelperResponse(ok: false, code: "invalid_interface", message: "Invalid sharing device name."),
            exitCode: 2
        )
    }
    guard primary != sharingDev else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "single_radio_conflict",
                message: "macOS cannot share \(primary) back onto the same Wi-Fi radio (\(sharingDev))."
            ),
            exitCode: 2
        )
    }
    let expectedBridge = request.expectedBridgeInterface ?? SharingConstants.defaultSharingInterface
    guard SharingValidator.isValidInterfaceName(expectedBridge) else {
        emitAndExit(
            HelperResponse(ok: false, code: "invalid_interface", message: "Invalid expected bridge interface."),
            exitCode: 2
        )
    }

    let keychainRef = request.keychainRef ?? SharingConstants.keychainService
    if let ssid = request.ssid, let passphrase = request.passphrase {
        let validation = SharingValidator.validate(ssid: ssid, passphrase: passphrase)
        guard validation == 0 else {
            emitAndExit(
                HelperResponse(
                    ok: false,
                    code: "invalid_credentials",
                    message: validation == 1 ? "Invalid SSID." : "Invalid passphrase."
                ),
                exitCode: 2
            )
        }
        let kcStatus = storePassphraseInKeychain(passphrase, service: keychainRef)
        guard kcStatus == errSecSuccess else {
            emitAndExit(
                HelperResponse(
                    ok: false,
                    code: "keychain_error",
                    message: "Failed to store passphrase in System Keychain (OSStatus \(kcStatus))."
                ),
                exitCode: 1
            )
        }
    }

    do {
        let updated = try NatPlist.updating(
            existingData: existingNatData,
            enabled: true,
            primaryInterface: primary,
            sharingDevices: [sharingDev],
            ssid: request.ssid,
            channel: request.channel ?? 11,
            securityType: (request.securityType ?? .wpa2).natPlistValue,
            airPortEnabled: true,
            keychainRef: keychainRef
        )
        try atomicWriteNatPlist(updated)
    } catch {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "nat_write_failed",
                message: "Failed to write com.apple.nat.plist: \(error.localizedDescription)"
            ),
            exitCode: 1
        )
    }

    guard let activeLabel = startInternetSharingDaemon() else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "launchd_start_failed",
                message: "Could not start com.apple.InternetSharing or com.apple.NetworkSharing via launchctl."
            ),
            exitCode: 1
        )
    }

    let timeoutMs = request.verifyTimeoutMs ?? SharingConstants.defaultVerifyTimeoutMs
    guard let live = waitForSharingInterface(expectedInterface: expectedBridge, timeoutMs: timeoutMs) else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "unconfirmed_start",
                message: "Internet Sharing daemon (\(activeLabel)) started, but \(expectedBridge) never came up with an IPv4 gateway address.",
                activeLabel: activeLabel
            ),
            exitCode: 1
        )
    }

    emitAndExit(
        HelperResponse(
            ok: true,
            code: "ok",
            message: "Internet Sharing started on \(live.interface) (\(live.gatewayIP)).",
            activeLabel: activeLabel,
            sharingInterface: live.interface,
            gatewayIP: live.gatewayIP
        ),
        exitCode: 0
    )
}
