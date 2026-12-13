import CHotspotCore
import Darwin
import Foundation
import Security
import SharingConfiguration

// Darwin <sys/un.h> local socket option constants defined explicitly to avoid SDK macro import gaps.
private let darwinSolLocal: Int32 = 0           // SOL_LOCAL
private let darwinLocalPeerPid: Int32 = 0x002   // LOCAL_PEERPID
private let darwinLocalPeerToken: Int32 = 0x006 // LOCAL_PEERTOKEN

private enum HelperMode {
    case oneShot(HelperAction)
    case daemon
}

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

private func parseHelperMode(_ args: [String]) -> HelperMode? {
    // Strictly accept ONLY `--daemon` or `--action <verb>`. Zero extra args or credentials allowed on argv.
    if args.count == 1, args[0] == "--daemon" {
        return .daemon
    }
    guard args.count == 2, args[0] == "--action", let action = HelperAction(rawValue: args[1]) else {
        return nil
    }
    return .oneShot(action)
}

private func readBoundedFD(_ fd: Int32, maxBytes: Int, stopAtNewline: Bool) -> Data? {
    var result = Data()
    let chunkSize = 4096
    var buf = [UInt8](repeating: 0, count: chunkSize)
    defer { MemoryScrub.zero(&buf) }

    while true {
        let n = read(fd, &buf, chunkSize)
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
        if stopAtNewline, let nlIdx = buf.prefix(n).firstIndex(of: 0x0A) {
            result.append(buf, count: nlIdx)
            break
        }
        result.append(buf, count: n)
    }
    return result
}

private func writeAllFD(_ fd: Int32, data: Data) {
    data.withUnsafeBytes { raw in
        guard let base = raw.baseAddress else { return }
        var written = 0
        while written < raw.count {
            let n = write(fd, base.advanced(by: written), raw.count - written)
            if n < 0 {
                if errno == EINTR { continue }
                return
            }
            if n == 0 { return }
            written += n
        }
    }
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

private func activeInterfaceIPv4s() -> [(interface: String, ip: String)] {
    var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
    guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else {
        return []
    }
    defer { freeifaddrs(ifaddrPtr) }

    var entries: [(interface: String, ip: String)] = []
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
        entries.append((name, ip))
    }
    return entries
}

private func snapshotActiveBridgeIPv4s() -> Set<String> {
    var snapshot = Set<String>()
    for entry in activeInterfaceIPv4s() where entry.interface.hasPrefix("bridge") {
        snapshot.insert(NatBridgeMatcher.snapshotKey(interface: entry.interface, ip: entry.ip))
    }
    return snapshot
}

private func findSharingInterfaceIPv4(
    expectedInterface: String,
    preExistingBridges: Set<String>
) -> (interface: String, gatewayIP: String)? {
    var fallback: (String, String)?
    for entry in activeInterfaceIPv4s() {
        guard NatBridgeMatcher.isValidSharingGateway(
            interface: entry.interface,
            ip: entry.ip,
            expectedInterface: expectedInterface,
            preExistingBridges: preExistingBridges
        ) else {
            continue
        }
        if entry.interface == expectedInterface {
            return (entry.interface, entry.ip)
        }
        if fallback == nil {
            fallback = (entry.interface, entry.ip)
        }
    }
    return fallback
}

private func waitForSharingInterface(
    expectedInterface: String,
    timeoutMs: Int,
    preExistingBridges: Set<String>
) -> (interface: String, gatewayIP: String)? {
    let clampedMs = max(1_000, min(20_000, timeoutMs))
    let deadlineNs = DispatchTime.now().uptimeNanoseconds + UInt64(clampedMs) * 1_000_000
    while true {
        if let found = findSharingInterfaceIPv4(
            expectedInterface: expectedInterface,
            preExistingBridges: preExistingBridges
        ) {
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

/// Safely stops Internet Sharing via `bootout` / `unload` WITHOUT calling `launchctl disable`
/// or `unload -w`, so System Settings' Internet Sharing toggle is never permanently disabled.
private func stopInternetSharingDaemon() {
    let plistPath = SharingConstants.internetSharingPlistPath
    for label in SharingConstants.internetSharingLabels {
        let domainTarget = "system/\(label)"
        _ = runLaunchctl(["bootout", domainTarget])
    }
    if FileManager.default.fileExists(atPath: plistPath) {
        _ = runLaunchctl(["unload", plistPath])
    }
}

private func rollbackUnconfirmedStart(existingNatData: Data?) {
    stopInternetSharingDaemon()
    if let existingNatData, !existingNatData.isEmpty {
        if (try? atomicWriteNatPlist(existingNatData)) != nil {
            return
        }
    }
    if let disabled = try? NatPlist.updating(
        existingData: existingNatData,
        enabled: false,
        airPortEnabled: false
    ) {
        try? atomicWriteNatPlist(disabled)
    }
}

// MARK: - Shared Request Execution (One-Shot CLI & LaunchDaemon)

private func handleRequest(
    _ request: HelperRequest,
    action: HelperAction,
    isDaemon: Bool
) -> (HelperResponse, Int32) {
    _ = isDaemon

    guard request.action == action else {
        return (
            HelperResponse(
                ok: false,
                code: "action_mismatch",
                message: "CLI --action verb does not match request action."
            ),
            2
        )
    }

    guard geteuid() == 0 else {
        return (
            HelperResponse(
                ok: false,
                code: "not_root",
                message: "Root privileges are required to modify macOS Internet Sharing."
            ),
            1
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
            return (
                HelperResponse(ok: true, code: "ok", message: "Internet Sharing stopped."),
                0
            )
        } catch {
            return (
                HelperResponse(
                    ok: false,
                    code: "nat_write_failed",
                    message: "Stopped daemon, but failed to update com.apple.nat.plist: \(error.localizedDescription)"
                ),
                1
            )
        }

    case .repairNat:
        stopInternetSharingDaemon()
        do {
            let repaired = try NatPlist.repair(existingData: existingNatData)
            try atomicWriteNatPlist(repaired)
            return (
                HelperResponse(ok: true, code: "ok", message: "com.apple.nat.plist repaired and reset to disabled state."),
                0
            )
        } catch {
            return (
                HelperResponse(
                    ok: false,
                    code: "repair_failed",
                    message: "Could not repair com.apple.nat.plist: \(error.localizedDescription)"
                ),
                1
            )
        }

    case .configure:
        guard let ssid = request.ssid, let passphrase = request.passphrase else {
            return (
                HelperResponse(ok: false, code: "missing_credentials", message: "SSID and passphrase are required."),
                2
            )
        }
        let validation = SharingValidator.validate(ssid: ssid, passphrase: passphrase)
        guard validation == 0 else {
            return (
                HelperResponse(
                    ok: false,
                    code: "invalid_credentials",
                    message: validation == 1 ? "Invalid SSID." : "Invalid passphrase."
                ),
                2
            )
        }
        if let primary = request.primaryInterface, !SharingValidator.isValidInterfaceName(primary) {
            return (
                HelperResponse(ok: false, code: "invalid_interface", message: "Invalid primary interface name."),
                2
            )
        }
        let sharingDev = request.sharingDevice ?? "en0"
        guard SharingValidator.isValidInterfaceName(sharingDev) else {
            return (
                HelperResponse(ok: false, code: "invalid_interface", message: "Invalid sharing interface name."),
                2
            )
        }
        if let primary = request.primaryInterface, primary == sharingDev {
            return (
                HelperResponse(
                    ok: false,
                    code: "single_radio_conflict",
                    message: "Primary uplink and Wi-Fi sharing device cannot be the same interface."
                ),
                2
            )
        }
        if let channel = request.channel, !SharingValidator.isValidChannel(channel) {
            return (
                HelperResponse(
                    ok: false,
                    code: "invalid_channel",
                    message: "Channel must be a valid 2.4 GHz (1-14) or standard 5 GHz Wi-Fi channel."
                ),
                2
            )
        }
        let keychainRef = request.keychainRef ?? SharingConstants.keychainService
        guard SharingValidator.isValidKeychainRef(keychainRef) else {
            return (
                HelperResponse(
                    ok: false,
                    code: "invalid_keychain_ref",
                    message: "Keychain reference must be 1 to 128 ASCII characters from [A-Za-z0-9._-]."
                ),
                2
            )
        }

        let kcStatus = storePassphraseInKeychain(passphrase, service: keychainRef)
        guard kcStatus == errSecSuccess else {
            return (
                HelperResponse(
                    ok: false,
                    code: "keychain_error",
                    message: "Failed to store passphrase in System Keychain (OSStatus \(kcStatus))."
                ),
                1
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
            return (
                HelperResponse(ok: true, code: "ok", message: "Internet Sharing configuration updated."),
                0
            )
        } catch {
            return (
                HelperResponse(
                    ok: false,
                    code: "nat_write_failed",
                    message: "Failed to write com.apple.nat.plist: \(error.localizedDescription)"
                ),
                1
            )
        }

    case .start:
        guard let primary = request.primaryInterface, SharingValidator.isValidInterfaceName(primary) else {
            return (
                HelperResponse(
                    ok: false,
                    code: "missing_uplink",
                    message: "A valid non-Wi-Fi primary uplink interface is required."
                ),
                2
            )
        }
        let sharingDev = request.sharingDevice ?? "en0"
        guard SharingValidator.isValidInterfaceName(sharingDev) else {
            return (
                HelperResponse(ok: false, code: "invalid_interface", message: "Invalid sharing device name."),
                2
            )
        }
        guard primary != sharingDev else {
            return (
                HelperResponse(
                    ok: false,
                    code: "single_radio_conflict",
                    message: "macOS cannot share \(primary) back onto the same Wi-Fi radio (\(sharingDev))."
                ),
                2
            )
        }
        let expectedBridge = request.expectedBridgeInterface ?? SharingConstants.defaultSharingInterface
        guard SharingValidator.isValidInterfaceName(expectedBridge) else {
            return (
                HelperResponse(ok: false, code: "invalid_interface", message: "Invalid expected bridge interface."),
                2
            )
        }
        if let channel = request.channel, !SharingValidator.isValidChannel(channel) {
            return (
                HelperResponse(
                    ok: false,
                    code: "invalid_channel",
                    message: "Channel must be a valid 2.4 GHz (1-14) or standard 5 GHz Wi-Fi channel."
                ),
                2
            )
        }
        let keychainRef = request.keychainRef ?? SharingConstants.keychainService
        guard SharingValidator.isValidKeychainRef(keychainRef) else {
            return (
                HelperResponse(
                    ok: false,
                    code: "invalid_keychain_ref",
                    message: "Keychain reference must be 1 to 128 ASCII characters from [A-Za-z0-9._-]."
                ),
                2
            )
        }

        if let ssid = request.ssid, let passphrase = request.passphrase {
            let validation = SharingValidator.validate(ssid: ssid, passphrase: passphrase)
            guard validation == 0 else {
                return (
                    HelperResponse(
                        ok: false,
                        code: "invalid_credentials",
                        message: validation == 1 ? "Invalid SSID." : "Invalid passphrase."
                    ),
                    2
                )
            }
            let kcStatus = storePassphraseInKeychain(passphrase, service: keychainRef)
            guard kcStatus == errSecSuccess else {
                return (
                    HelperResponse(
                        ok: false,
                        code: "keychain_error",
                        message: "Failed to store passphrase in System Keychain (OSStatus \(kcStatus))."
                    ),
                    1
                )
            }
        }

        // Snapshot all active bridge* interfaces before enabling Internet Sharing so pre-existing
        // Docker/VM bridge100 interfaces cannot spoof a newly activated sharing gateway.
        let preExistingBridges = snapshotActiveBridgeIPv4s()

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
            return (
                HelperResponse(
                    ok: false,
                    code: "nat_write_failed",
                    message: "Failed to write com.apple.nat.plist: \(error.localizedDescription)"
                ),
                1
            )
        }

        guard let activeLabel = startInternetSharingDaemon() else {
            rollbackUnconfirmedStart(existingNatData: existingNatData)
            return (
                HelperResponse(
                    ok: false,
                    code: "launchd_start_failed",
                    message: "Could not start com.apple.InternetSharing or com.apple.NetworkSharing via launchctl."
                ),
                1
            )
        }

        let timeoutMs = request.verifyTimeoutMs ?? SharingConstants.defaultVerifyTimeoutMs
        guard let live = waitForSharingInterface(
            expectedInterface: expectedBridge,
            timeoutMs: timeoutMs,
            preExistingBridges: preExistingBridges
        ) else {
            rollbackUnconfirmedStart(existingNatData: existingNatData)
            return (
                HelperResponse(
                    ok: false,
                    code: "unconfirmed_start",
                    message: "Internet Sharing daemon (\(activeLabel)) started, but \(expectedBridge) never came up with an IPv4 gateway address in 192.168.2.0/24.",
                    activeLabel: activeLabel
                ),
                1
            )
        }

        return (
            HelperResponse(
                ok: true,
                code: "ok",
                message: "Internet Sharing started on \(live.interface) (\(live.gatewayIP)).",
                activeLabel: activeLabel,
                sharingInterface: live.interface,
                gatewayIP: live.gatewayIP
            ),
            0
        )
    }
}

// MARK: - Authenticated Local LaunchDaemon IPC Server (`--daemon`)

@_silgen_name("proc_pidpath")
private func c_proc_pidpath(_ pid: Int32, _ buffer: UnsafeMutableRawPointer?, _ buffersize: UInt32) -> Int32

private func executablePath(for pid: pid_t) -> String? {
    let bufferSize = Int(MAXPATHLEN) * 4 // 4096 (PROC_PIDPATHINFO_MAXSIZE)
    var buf = [CChar](repeating: 0, count: bufferSize)
    let written = buf.withUnsafeMutableBufferPointer { ptr -> Int32 in
        guard let base = ptr.baseAddress else { return -1 }
        return c_proc_pidpath(pid, UnsafeMutableRawPointer(base), UInt32(bufferSize))
    }
    guard written > 0 else { return nil }
    return URL(fileURLWithPath: String(cString: buf)).resolvingSymlinksInPath().path
}

private func isAlphanumericAscii(_ value: String) -> Bool {
    guard !value.isEmpty else { return false }
    return value.unicodeScalars.allSatisfy { s in
        let v = s.value
        return (v >= 0x30 && v <= 0x39) || (v >= 0x41 && v <= 0x5A) || (v >= 0x61 && v <= 0x7A)
    }
}

private func copySigningInfo(for code: SecCode) -> [String: Any]? {
    var staticCode: SecStaticCode?
    guard SecCodeCopyStaticCode(code, SecCSFlags(), &staticCode) == errSecSuccess,
          let resolvedStatic = staticCode else {
        return nil
    }
    var infoCF: CFDictionary?
    let flags = SecCSFlags(rawValue: UInt32(kSecCSSigningInformation))
    guard SecCodeCopySigningInformation(resolvedStatic, flags, &infoCF) == errSecSuccess,
          let info = infoCF as? [String: Any] else {
        return nil
    }
    return info
}

private func selfTeamIdentifier() -> String? {
    var selfCode: SecCode?
    guard SecCodeCopySelf(SecCSFlags(), &selfCode) == errSecSuccess,
          let own = selfCode,
          let info = copySigningInfo(for: own),
          let team = info[kSecCodeInfoTeamIdentifier as String] as? String,
          isAlphanumericAscii(team) else {
        return nil
    }
    return team
}

private func expectedPeerAppPath() -> (path: String, isBundled: Bool)? {
    guard let selfPath = executablePath(for: getpid()) else {
        return nil
    }
    let selfURL = URL(fileURLWithPath: selfPath)
    let helpersDir = selfURL.deletingLastPathComponent()
    let contentsDir = helpersDir.deletingLastPathComponent()
    let bundleDir = contentsDir.deletingLastPathComponent()

    if helpersDir.lastPathComponent == "Helpers"
        && contentsDir.lastPathComponent == "Contents"
        && bundleDir.pathExtension == "app" {
        let appExec = contentsDir
            .appendingPathComponent("MacOS/OneClickHotspotApp")
            .resolvingSymlinksInPath()
            .path
        return (appExec, true)
    }

    let siblingExec = helpersDir
        .appendingPathComponent("OneClickHotspotApp")
        .resolvingSymlinksInPath()
        .path
    return (siblingExec, false)
}

private func authenticatePeer(clientFd: Int32, expectedApp: (path: String, isBundled: Bool), ownTeamId: String?) -> Bool {
    var peerUid: uid_t = 0
    var peerGid: gid_t = 0
    guard getpeereid(clientFd, &peerUid, &peerGid) == 0 else {
        return false
    }

    var peerPid: pid_t = 0
    var pidLen = socklen_t(MemoryLayout<pid_t>.size)
    guard getsockopt(clientFd, darwinSolLocal, darwinLocalPeerPid, &peerPid, &pidLen) == 0,
          peerPid > 0 else {
        return false
    }

    guard let peerPath = executablePath(for: peerPid), peerPath == expectedApp.path else {
        return false
    }

    var auditToken = audit_token_t()
    var tokenLen = socklen_t(MemoryLayout<audit_token_t>.size)
    let tokenResult = getsockopt(clientFd, darwinSolLocal, darwinLocalPeerToken, &auditToken, &tokenLen)
    guard tokenResult == 0, Int(tokenLen) == MemoryLayout<audit_token_t>.size else {
        return false
    }

    let tokenData = withUnsafeBytes(of: &auditToken) { Data($0) }
    let guestAttrs: [CFString: Any] = [kSecGuestAttributeAudit: tokenData]

    var guestCode: SecCode?
    guard SecCodeCopyGuestWithAttributes(nil, guestAttrs as CFDictionary, SecCSFlags(), &guestCode) == errSecSuccess,
          let peerCode = guestCode else {
        return false
    }

    guard SecCodeCheckValidity(peerCode, SecCSFlags(), nil) == errSecSuccess else {
        return false
    }

    if let teamId = ownTeamId {
        let reqString = "anchor apple generic and identifier \"\(SharingConstants.bundleIdentifier)\" and certificate leaf[subject.OU] = \"\(teamId)\""
        var requirement: SecRequirement?
        guard SecRequirementCreateWithString(reqString as CFString, SecCSFlags(), &requirement) == errSecSuccess,
              let req = requirement else {
            return false
        }
        return SecCodeCheckValidity(peerCode, SecCSFlags(), req) == errSecSuccess
    }

    // Ad-hoc signed build: require valid code signature (checked above), exact bundle app path,
    // and expected bundle/executable identifier.
    guard let peerInfo = copySigningInfo(for: peerCode),
          let peerIdentifier = peerInfo[kSecCodeInfoIdentifier as String] as? String else {
        return false
    }
    if expectedApp.isBundled {
        return peerIdentifier == SharingConstants.bundleIdentifier
    }
    return peerIdentifier == SharingConstants.bundleIdentifier || peerIdentifier == "OneClickHotspotApp"
}

private func makeSockAddrUn(pathBytes: [UInt8]) -> sockaddr_un {
    var addr = sockaddr_un()
    addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
    addr.sun_family = sa_family_t(AF_UNIX)
    withUnsafeMutableBytes(of: &addr.sun_path) { raw in
        raw.initializeMemory(as: UInt8.self, repeating: 0)
        for (idx, byte) in pathBytes.enumerated() where idx < raw.count - 1 {
            raw[idx] = byte
        }
    }
    return addr
}

private func setSocketTimeouts(fd: Int32, readMs: Int, writeMs: Int) {
    var rtv = timeval(
        tv_sec: readMs / 1000,
        tv_usec: __darwin_suseconds_t((readMs % 1000) * 1000)
    )
    _ = setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, socklen_t(MemoryLayout<timeval>.size))

    var wtv = timeval(
        tv_sec: writeMs / 1000,
        tv_usec: __darwin_suseconds_t((writeMs % 1000) * 1000)
    )
    _ = setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &wtv, socklen_t(MemoryLayout<timeval>.size))
}

private func sendDaemonResponse(fd: Int32, response: HelperResponse) {
    let encoder = JSONEncoder()
    guard var data = try? encoder.encode(response) else { return }
    data.append(0x0A)
    writeAllFD(fd, data: data)
}

private func runDaemon() -> Never {
    guard geteuid() == 0 else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "not_root",
                message: "Root privileges are required to run OneClickHotspotHelper in daemon mode."
            ),
            exitCode: 1
        )
    }

    guard let expectedApp = expectedPeerAppPath() else {
        emitAndExit(
            HelperResponse(
                ok: false,
                code: "self_path_unknown",
                message: "Could not resolve helper executable path for peer authentication."
            ),
            exitCode: 1
        )
    }
    let ownTeamId = selfTeamIdentifier()

    _ = signal(SIGPIPE, SIG_IGN)

    let socketPath = SharingConstants.helperSocketPath
    let pathBytes = Array(socketPath.utf8)
    let maxSunPath = MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1
    guard !pathBytes.isEmpty, pathBytes.count <= maxSunPath else {
        exit(1)
    }

    var st = stat()
    if lstat(socketPath, &st) == 0 {
        if (st.st_mode & S_IFMT) == S_IFLNK {
            exit(1)
        }
        guard st.st_uid == 0 else {
            exit(1)
        }
        guard unlink(socketPath) == 0 else {
            exit(1)
        }
    }

    let listenFd = socket(AF_UNIX, SOCK_STREAM, 0)
    guard listenFd >= 0 else {
        exit(1)
    }

    var noSigPipe: Int32 = 1
    _ = setsockopt(listenFd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

    var addr = makeSockAddrUn(pathBytes: pathBytes)
    let oldMask = umask(0o111)
    let bindResult = withUnsafePointer(to: &addr) { ptr in
        ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
            bind(listenFd, sockPtr, socklen_t(MemoryLayout<sockaddr_un>.size))
        }
    }
    _ = umask(oldMask)

    guard bindResult == 0 else {
        close(listenFd)
        exit(1)
    }

    // Verify bound node is a root-owned socket before opening permissions for authenticated local clients.
    guard lstat(socketPath, &st) == 0,
          (st.st_mode & S_IFMT) == S_IFSOCK,
          st.st_uid == 0,
          chmod(socketPath, 0o666) == 0 else {
        close(listenFd)
        _ = unlink(socketPath)
        exit(1)
    }

    guard listen(listenFd, 8) == 0 else {
        close(listenFd)
        _ = unlink(socketPath)
        exit(1)
    }

    _ = signal(SIGTERM, SIG_IGN)
    _ = signal(SIGINT, SIG_IGN)
    let signalQueue = DispatchQueue(label: "io.github.slowcooker648.oneclickhotspot.helper.signals")
    let termSource = DispatchSource.makeSignalSource(signal: SIGTERM, queue: signalQueue)
    termSource.setEventHandler {
        _ = shutdown(listenFd, SHUT_RDWR)
        close(listenFd)
        _ = unlink(socketPath)
        exit(0)
    }
    termSource.resume()

    let intSource = DispatchSource.makeSignalSource(signal: SIGINT, queue: signalQueue)
    intSource.setEventHandler {
        _ = shutdown(listenFd, SHUT_RDWR)
        close(listenFd)
        _ = unlink(socketPath)
        exit(0)
    }
    intSource.resume()

    while true {
        var clientAddr = sockaddr_storage()
        var clientLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
        let clientFd = withUnsafeMutablePointer(to: &clientAddr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                accept(listenFd, sockPtr, &clientLen)
            }
        }
        if clientFd < 0 {
            let err = errno
            if err == EINTR { continue }
            if err == ECONNABORTED || err == EAGAIN || err == EMFILE || err == ENFILE {
                usleep(50_000)
                continue
            }
            close(listenFd)
            _ = unlink(socketPath)
            exit(1)
        }

        autoreleasepool {
            defer { close(clientFd) }

            var clientNoSigPipe: Int32 = 1
            _ = setsockopt(clientFd, SOL_SOCKET, SO_NOSIGPIPE, &clientNoSigPipe, socklen_t(MemoryLayout<Int32>.size))
            setSocketTimeouts(fd: clientFd, readMs: 5_000, writeMs: 5_000)

            guard authenticatePeer(clientFd: clientFd, expectedApp: expectedApp, ownTeamId: ownTeamId) else {
                sendDaemonResponse(
                    fd: clientFd,
                    response: HelperResponse(
                        ok: false,
                        code: "unauthorized_peer",
                        message: "Client process failed code signature or bundle path verification."
                    )
                )
                return
            }

            guard var payload = readBoundedFD(
                clientFd,
                maxBytes: SharingConstants.maxHelperStdinBytes,
                stopAtNewline: true
            ) else {
                sendDaemonResponse(
                    fd: clientFd,
                    response: HelperResponse(
                        ok: false,
                        code: "invalid_request",
                        message: "Helper IPC payload exceeded size limit or could not be read."
                    )
                )
                return
            }

            let request: HelperRequest
            do {
                request = try JSONDecoder().decode(HelperRequest.self, from: payload)
            } catch {
                MemoryScrub.zero(&payload)
                sendDaemonResponse(
                    fd: clientFd,
                    response: HelperResponse(
                        ok: false,
                        code: "invalid_json",
                        message: "Helper IPC JSON payload is malformed."
                    )
                )
                return
            }
            // Scrub raw JSON bytes (which may contain passphrase) immediately after decoding.
            MemoryScrub.zero(&payload)

            let (response, _) = handleRequest(request, action: request.action, isDaemon: true)
            sendDaemonResponse(fd: clientFd, response: response)
        }
    }

    close(listenFd)
    _ = unlink(socketPath)
    exit(1)
}

// MARK: - Main Entrypoint

let cliArgs = Array(CommandLine.arguments.dropFirst())
guard let mode = parseHelperMode(cliArgs) else {
    emitAndExit(
        HelperResponse(
            ok: false,
            code: "invalid_args",
            message: "Usage: OneClickHotspotHelper --action <start|stop|configure|repair-nat> | --daemon"
        ),
        exitCode: 2
    )
}

switch mode {
case .daemon:
    runDaemon()

case .oneShot(let action):
    guard var stdinData = readBoundedFD(
        STDIN_FILENO,
        maxBytes: SharingConstants.maxHelperStdinBytes,
        stopAtNewline: false
    ) else {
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

    let (response, exitCode) = handleRequest(request, action: action, isDaemon: false)
    emitAndExit(response, exitCode: exitCode)
}
