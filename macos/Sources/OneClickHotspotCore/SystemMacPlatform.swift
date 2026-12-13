#if os(macOS)
import CoreWLAN
import Darwin
import Foundation
import Network
import Security
import ServiceManagement
import SharingConfiguration
import SystemConfiguration

public final class SystemMacPlatform: MacPlatform, @unchecked Sendable {
    public let logDirectoryPath: String
    private let defaults: UserDefaults
    private let pathLock = NSLock()
    private var pathMonitor: NWPathMonitor?
    private var pathQueue: DispatchQueue?
    private var isPathExpensive: Bool = false
    private var isPathConstrained: Bool = false
    private var pathInterfaceNames: Set<String> = []
    private let helperPathOverride: String?

    public init(
        logDirectoryPath: String = SupportLogConstants.defaultLogDirectory(),
        defaults: UserDefaults = .standard,
        helperPathOverride: String? = nil
    ) {
        self.logDirectoryPath = logDirectoryPath
        self.defaults = defaults
        self.helperPathOverride = helperPathOverride
    }

    deinit {
        stopMonitoringNetworkChanges()
    }

    public var isRoot: Bool {
        geteuid() == 0 || getuid() == 0
    }

    public var osDescription: String {
        let v = ProcessInfo.processInfo.operatingSystemVersion
        #if arch(arm64)
        let arch = "arm64"
        #elseif arch(x86_64)
        let arch = "x86_64"
        #else
        let arch = "unknown"
        #endif
        return "macOS \(v.majorVersion).\(v.minorVersion).\(v.patchVersion) (\(arch))"
    }

    public func readWifiRadio() -> WifiRadioStatus {
        guard let iface = CWWiFiClient.shared().interface() else {
            return WifiRadioStatus()
        }
        let power = iface.powerOn()
        let name = iface.interfaceName
        let country = iface.countryCode()
        let supported = (iface.supportedWLANChannels() ?? [])
            .map(\.channelNumber)
            .sorted()
        let currentChan = iface.wlanChannel()
        let currentNum = currentChan?.channelNumber
        let freqKhz = currentChan.flatMap { Self.channelToKilohertz($0) }
        let ssid = iface.ssid()
        let bssid = iface.bssid()
        let associatedLikely = currentChan != nil || iface.rssiValue() != 0
        // macOS 14+ redacts SSID and BSSID to nil when Location Services is not authorized.
        let redacted = power && associatedLikely && ssid == nil && bssid == nil

        return WifiRadioStatus(
            interfaceName: name,
            powerOn: power,
            countryCode: country,
            supportedChannels: supported,
            currentChannel: currentNum,
            currentFrequencyKhz: freqKhz,
            ssid: ssid,
            bssid: bssid,
            locationServicesRedacted: redacted
        )
    }

    private static func channelToKilohertz(_ channel: CWChannel) -> UInt32? {
        let num = channel.channelNumber
        switch channel.channelBand {
        case .band2GHz:
            if num == 14 { return 2_484_000 }
            if (1...13).contains(num) { return UInt32(2_407_000 + num * 5_000) }
            return nil
        case .band5GHz:
            if num > 0 { return UInt32(5_000_000 + num * 5_000) }
            return nil
        case .band6GHz:
            if num > 0 { return UInt32(5_950_000 + num * 5_000) }
            return nil
        case .bandUnknown:
            return nil
        @unknown default:
            return nil
        }
    }

    public func listNetworkSources() -> [NetworkSource] {
        let store = SCDynamicStoreCreate(nil, "OneClickHotspot" as CFString, nil, nil)
        let globalIPv4 = store.flatMap {
            SCDynamicStoreCopyValue($0, "State:/Network/Global/IPv4" as CFString) as? [String: Any]
        }
        let defaultBsd = globalIPv4?["PrimaryInterface"] as? String
        let builtInWifiBsd = CWWiFiClient.shared().interface()?.interfaceName

        let ifconfigOutput = runReadOnlyCommand("/sbin/ifconfig", arguments: [])
        let ifconfigAddresses = Self.parseIfconfigIPv4(ifconfigOutput)

        let (meteredPath, meteredIfaces) = pathLock.withLock {
            (isPathExpensive || isPathConstrained, pathInterfaceNames)
        }

        var results: [NetworkSource] = []
        var seen = Set<String>()

        if let scInterfaces = SCNetworkInterfaceCopyAll() as? [SCNetworkInterface] {
            for scIface in scInterfaces {
                guard let bsd = SCNetworkInterfaceGetBSDName(scIface) as String?,
                      !bsd.isEmpty,
                      seen.insert(bsd).inserted else {
                    continue
                }

                let rawName = (SCNetworkInterfaceGetLocalizedDisplayName(scIface) as String?) ?? bsd
                let displayName = SharingValidator.sanitizeDisplayName(rawName)
                let typeStr = (SCNetworkInterfaceGetInterfaceType(scIface) as String?) ?? ""

                let kind = Self.classifyInterface(bsd: bsd, scType: typeStr, displayName: displayName)
                let isBuiltInWifi = (bsd == builtInWifiBsd)
                    || (kind == .wifi && builtInWifiBsd == nil && bsd == "en0")

                let ipv4State = store.flatMap {
                    SCDynamicStoreCopyValue($0, "State:/Network/Interface/\(bsd)/IPv4" as CFString) as? [String: Any]
                }
                let scIp = (ipv4State?["Addresses"] as? [String])?.first
                let scMask = (ipv4State?["SubnetMasks"] as? [String])?.first
                let fallback = ifconfigAddresses[bsd]

                let ip = scIp ?? fallback?.ip
                let mask = scMask ?? fallback?.mask
                let cidr = (ip != nil && mask != nil) ? Self.ipv4Cidr(ip: ip!, mask: mask!) : nil
                let isOnline = ip != nil && !(ip!.hasPrefix("169.254.")) && !(ip!.hasPrefix("127."))
                let isDefault = (bsd == defaultBsd)
                let isMetered = (kind == .cellular || kind == .usbTether)
                    || (meteredPath && (meteredIfaces.contains(bsd) || isDefault))

                results.append(NetworkSource(
                    id: bsd,
                    displayName: displayName.isEmpty ? bsd : displayName,
                    kind: kind,
                    isBuiltInWifi: isBuiltInWifi,
                    isOnline: isOnline,
                    isPhysical: true,
                    isDefaultRoute: isDefault,
                    isMetered: isMetered,
                    ipv4Address: ip,
                    cidr: cidr
                ))
            }
        }

        return results
    }

    public func readNatConfiguration() -> NatConfiguration? {
        guard let data = FileManager.default.contents(atPath: SharingConstants.natPlistPath) else {
            return nil
        }
        return try? NatPlist.parse(data: data)
    }

    public func readLaunchdStatuses() -> [LaunchdServiceStatus] {
        SharingConstants.internetSharingLabels.map { label in
            let output = runReadOnlyCommand("/bin/launchctl", arguments: ["print", "system/\(label)"])
            return Self.parseLaunchctlPrint(label: label, output: output)
        }
    }

    public func readTetherInfo() -> TetherInfo {
        let nat = readNatConfiguration()
        let statuses = readLaunchdStatuses()
        let running = statuses.first(where: \.running)

        let ifconfigOutput = runReadOnlyCommand("/sbin/ifconfig", arguments: [])
        let addresses = Self.parseIfconfigIPv4(ifconfigOutput)

        // Locate active sharing bridge interface (bridge100 or other bridge10x in 192.168.2.0/24).
        var bridgeName: String?
        var gatewayIP: String?
        if let info = addresses[SharingConstants.defaultSharingInterface],
           NatBridgeMatcher.isValidSharingGateway(
               interface: SharingConstants.defaultSharingInterface,
               ip: info.ip,
               expectedInterface: SharingConstants.defaultSharingInterface,
               preExistingBridges: []
           ) {
            bridgeName = SharingConstants.defaultSharingInterface
            gatewayIP = info.ip
        } else if let match = addresses.first(where: {
            NatBridgeMatcher.isValidSharingGateway(
                interface: $0.key,
                ip: $0.value.ip,
                expectedInterface: SharingConstants.defaultSharingInterface,
                preExistingBridges: []
            )
        }) {
            bridgeName = match.key
            gatewayIP = match.value.ip
        }

        let clients = bridgeName != nil ? listConnectedClients(sharingInterface: bridgeName) : []

        let state: TetherState
        if running != nil && gatewayIP != nil {
            state = .on
        } else if nat?.enabled == true && running != nil {
            state = .transition
        } else if nat?.enabled == true && gatewayIP != nil {
            state = .on
        } else {
            state = .off
        }

        return TetherInfo(
            state: state,
            clients: clients.count,
            maxClients: SharingConstants.defaultMaxClients,
            sharingInterface: bridgeName,
            gatewayIP: gatewayIP,
            activeLaunchdLabel: running?.label
        )
    }

    public func listConnectedClients(sharingInterface: String?) -> [ClientDevice] {
        let leasesContent = (try? String(contentsOfFile: SharingConstants.dhcpLeasesPath, encoding: .utf8)) ?? ""
        let leases = DhcpLeasesParser.parse(leasesContent)
        let arpOutput = runReadOnlyCommand("/usr/sbin/arp", arguments: ["-an"])
        let filter = sharingInterface ?? SharingConstants.defaultSharingInterface
        let arpEntries = ArpParser.parse(arpOutput, interfaceFilter: filter)

        var byMac: [String: ClientDevice] = [:]
        for lease in leases {
            let dev = ClientDevice(hostName: lease.name, ipAddress: lease.ipAddress, macAddress: lease.macAddress)
            byMac[dev.canonicalMac] = dev
        }
        for entry in arpEntries {
            let candidate = ClientDevice(hostName: entry.hostName, ipAddress: entry.ipAddress, macAddress: entry.macAddress)
            if var existing = byMac[candidate.canonicalMac] {
                if existing.hostName.isEmpty && !candidate.hostName.isEmpty {
                    existing.hostName = candidate.hostName
                }
                if existing.ipAddress.isEmpty {
                    existing.ipAddress = candidate.ipAddress
                }
                byMac[candidate.canonicalMac] = existing
            } else {
                byMac[candidate.canonicalMac] = candidate
            }
        }

        return byMac.values.sorted { lhs, rhs in
            if lhs.ipAddress != rhs.ipAddress { return lhs.ipAddress < rhs.ipAddress }
            return lhs.macAddress < rhs.macAddress
        }
    }

    public func readRoutes() -> [RouteInfo] {
        let output = runReadOnlyCommand("/usr/sbin/netstat", arguments: ["-rn", "-f", "inet"])
        return Self.parseNetstatRoutes(output)
    }

    public func readFirewallStatus() -> FirewallStatus {
        let pfOut = runReadOnlyCommand("/sbin/pfctl", arguments: ["-s", "info"])
        let pfEnabled = pfOut.lowercased().contains("status: enabled")

        let fwGlobal = runReadOnlyCommand(
            "/usr/libexec/ApplicationFirewall/socketfilterfw",
            arguments: ["--getglobalstate"]
        )
        let fwStealth = runReadOnlyCommand(
            "/usr/libexec/ApplicationFirewall/socketfilterfw",
            arguments: ["--getstealthmode"]
        )
        return FirewallStatus(
            pfEnabled: pfEnabled,
            applicationFirewallEnabled: fwGlobal.lowercased().contains("enabled"),
            stealthMode: fwStealth.lowercased().contains("enabled")
        )
    }

    public func probeDnsGateway(_ gateway: String, timeoutMs: UInt32) -> Int {
        HotspotCoreBridge.probeDnsGateway(gateway, timeoutMs: timeoutMs)
    }

    public func readAccessPointConfig() -> AccessPointConfig {
        let nat = readNatConfiguration()
        let savedSsid = readPreference("ssid")
        let natSsid = nat?.airPort?.networkName
        let defaultName = (SCDynamicStoreCopyComputerName(nil, nil) as String?)
            .map { "\($0) Hotspot" } ?? "Mac Hotspot"
        let ssid = [savedSsid, natSsid, defaultName]
            .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
            .first { !$0.isEmpty } ?? "Mac Hotspot"

        let passphrase = loadKeychainPassphrase() ?? ""
        let channel = nat?.airPort?.channel ?? Int(readPreference("channel") ?? "") ?? 11
        let security = WifiSecurityType.fromNatPlistValue(nat?.airPort?.securityType ?? readPreference("security"))
        let band = WifiBandPreference.fromChannel(channel)
        let sharingDev = readWifiRadio().interfaceName ?? nat?.sharingDevices.first ?? "en0"
        let primary = nat?.primaryInterface ?? readPreference("selectedUplink")

        return AccessPointConfig(
            ssid: String(ssid.prefix(32)),
            passphrase: passphrase,
            band: band,
            channel: channel,
            security: security,
            primaryInterface: primary,
            sharingDevice: sharingDev
        )
    }

    public func saveAccessPointConfig(_ config: AccessPointConfig) throws {
        try saveKeychainPassphrase(config.passphrase)
        try writePreference("ssid", value: config.ssid)
        try writePreference("channel", value: String(config.channel))
        try writePreference("security", value: config.security.rawValue)
        if let primary = config.primaryInterface {
            try writePreference("selectedUplink", value: primary)
        }
    }

    /// Executes the allowlisted privileged helper:
    /// - When already root (or an explicit `helperPathOverride` is configured), runs the one-shot
    ///   binary directly with ONLY `--action <verb>` on argv and JSON over stdin.
    /// - Otherwise registers/connects to the root `SMAppService.daemon` helper over its
    ///   root-owned Unix domain socket, verifying `getpeereid == 0` before sending any secrets.
    public func runHelper(_ request: HelperRequest) async -> HelperResponse {
        if helperPathOverride != nil || geteuid() == 0 {
            guard let helperURL = resolveHelperURL() else {
                return HelperResponse(
                    ok: false,
                    code: "helper_not_found",
                    message: "OneClickHotspotHelper binary was not found in the application bundle."
                )
            }
            guard !SupportLogger.isSymlink(helperURL.path) else {
                return HelperResponse(
                    ok: false,
                    code: "helper_symlink_refused",
                    message: "Refusing to execute helper through a symbolic link."
                )
            }

            return await withCheckedContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async {
                    let response = Self.executeHelperProcess(helperURL: helperURL, request: request)
                    continuation.resume(returning: response)
                }
            }
        }

        guard Bundle.main.bundleURL.pathExtension == "app" else {
            return HelperResponse(
                ok: false,
                code: "app_bundle_required",
                message: "Run One Click Hotspot from One Click Hotspot.app so macOS can register the background Internet Sharing helper."
            )
        }

        let service = SMAppService.daemon(plistName: SharingConstants.helperDaemonPlistName)
        if service.status == .notRegistered {
            do {
                try service.register()
            } catch {
                if service.status == .requiresApproval {
                    return HelperResponse(
                        ok: false,
                        code: SharingConstants.helperApprovalRequiredCode,
                        message: "Approve One Click Hotspot's background helper in System Settings -> General -> Login Items, then try again."
                    )
                }
                if service.status == .notFound {
                    return HelperResponse(
                        ok: false,
                        code: "helper_not_found",
                        message: "The background helper LaunchDaemon plist (\(SharingConstants.helperDaemonPlistName)) was not found in One Click Hotspot.app."
                    )
                }
                return HelperResponse(
                    ok: false,
                    code: "helper_registration_failed",
                    message: "Could not register the background Internet Sharing helper: \(error.localizedDescription)"
                )
            }
        }

        switch service.status {
        case .enabled:
            return await withCheckedContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async {
                    let response = Self.sendDaemonRequest(request)
                    continuation.resume(returning: response)
                }
            }
        case .requiresApproval, .notRegistered:
            return HelperResponse(
                ok: false,
                code: SharingConstants.helperApprovalRequiredCode,
                message: "Approve One Click Hotspot's background helper in System Settings -> General -> Login Items, then try again."
            )
        case .notFound:
            return HelperResponse(
                ok: false,
                code: "helper_not_found",
                message: "The background helper LaunchDaemon plist (\(SharingConstants.helperDaemonPlistName)) was not found in One Click Hotspot.app."
            )
        @unknown default:
            return HelperResponse(
                ok: false,
                code: SharingConstants.helperApprovalRequiredCode,
                message: "Approve One Click Hotspot's background helper in System Settings -> General -> Login Items, then try again."
            )
        }
    }

    private static func sendDaemonRequest(
        _ request: HelperRequest,
        socketPath: String = SharingConstants.helperSocketPath
    ) -> HelperResponse {
        let pathBytes = Array(socketPath.utf8)
        let maxSunPath = MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1
        guard !pathBytes.isEmpty, pathBytes.count <= maxSunPath else {
            return HelperResponse(
                ok: false,
                code: "invalid_helper_socket",
                message: "Privileged helper socket path is invalid."
            )
        }

        var payloadData: Data
        do {
            payloadData = try JSONEncoder().encode(request)
            payloadData.append(0x0A)
        } catch {
            return HelperResponse(
                ok: false,
                code: "encode_failed",
                message: "Could not encode helper request."
            )
        }
        defer { MemoryScrub.zero(&payloadData) }

        var addr = sockaddr_un()
        addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        addr.sun_family = sa_family_t(AF_UNIX)
        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            raw.initializeMemory(as: UInt8.self, repeating: 0)
            for (idx, byte) in pathBytes.enumerated() where idx < raw.count - 1 {
                raw[idx] = byte
            }
        }

        var connectedFd: Int32 = -1
        for attempt in 0..<20 {
            var st = stat()
            if lstat(socketPath, &st) == 0 {
                guard (st.st_mode & S_IFMT) == S_IFSOCK, st.st_uid == 0 else {
                    return HelperResponse(
                        ok: false,
                        code: "helper_untrusted_peer",
                        message: "Refusing to connect to a non-root or symlinked helper socket."
                    )
                }

                let fd = socket(AF_UNIX, SOCK_STREAM, 0)
                if fd >= 0 {
                    var noSigPipe: Int32 = 1
                    _ = setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
                    var rtv = timeval(tv_sec: 25, tv_usec: 0)
                    _ = setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, socklen_t(MemoryLayout<timeval>.size))
                    var wtv = timeval(tv_sec: 5, tv_usec: 0)
                    _ = setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &wtv, socklen_t(MemoryLayout<timeval>.size))

                    let res = withUnsafePointer(to: &addr) { ptr in
                        ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                            connect(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_un>.size))
                        }
                    }
                    if res == 0 {
                        connectedFd = fd
                        break
                    }
                    close(fd)
                }
            }
            if attempt < 19 {
                usleep(150_000)
            }
        }

        guard connectedFd >= 0 else {
            return HelperResponse(
                ok: false,
                code: "helper_unreachable",
                message: "Could not connect to the privileged background helper. Verify it is allowed in System Settings -> General -> Login Items and try again."
            )
        }
        defer { close(connectedFd) }

        // Verify the connected peer is running as root (uid 0) before transmitting any credentials.
        var peerUid: uid_t = 0
        var peerGid: gid_t = 0
        guard getpeereid(connectedFd, &peerUid, &peerGid) == 0, peerUid == 0 else {
            return HelperResponse(
                ok: false,
                code: "helper_untrusted_peer",
                message: "Refusing to send hotspot credentials to a non-root helper process."
            )
        }

        let writeOk = payloadData.withUnsafeBytes { raw -> Bool in
            guard let base = raw.baseAddress else { return false }
            var written = 0
            while written < raw.count {
                let n = write(connectedFd, base.advanced(by: written), raw.count - written)
                if n < 0 {
                    if errno == EINTR { continue }
                    return false
                }
                if n == 0 { return false }
                written += n
            }
            return true
        }
        guard writeOk else {
            return HelperResponse(
                ok: false,
                code: "helper_write_failed",
                message: "Failed to send request to the privileged background helper."
            )
        }
        _ = shutdown(connectedFd, SHUT_WR)

        var responseData = Data()
        let maxResponseBytes = 64 * 1024
        var chunk = [UInt8](repeating: 0, count: 4096)
        while true {
            let n = read(connectedFd, &chunk, chunk.count)
            if n < 0 {
                if errno == EINTR { continue }
                break
            }
            if n == 0 { break }
            if responseData.count + n > maxResponseBytes {
                return HelperResponse(
                    ok: false,
                    code: "invalid_helper_response",
                    message: "Privileged helper response exceeded the maximum allowed size."
                )
            }
            responseData.append(chunk, count: n)
        }

        if let decoded = try? JSONDecoder().decode(HelperResponse.self, from: responseData) {
            return decoded
        }

        return HelperResponse(
            ok: false,
            code: "invalid_helper_response",
            message: "Privileged background helper returned an unreadable response."
        )
    }

    private static func executeHelperProcess(helperURL: URL, request: HelperRequest) -> HelperResponse {
        let process = Process()
        process.executableURL = helperURL
        // Strict allowlisted argv: ONLY `--action <verb>`. Zero credentials or user strings on argv.
        process.arguments = ["--action", request.action.rawValue]

        let stdinPipe = Pipe()
        let stdoutPipe = Pipe()
        let stderrPipe = Pipe()
        process.standardInput = stdinPipe
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe

        var payloadData: Data
        do {
            payloadData = try JSONEncoder().encode(request)
        } catch {
            return HelperResponse(
                ok: false,
                code: "encode_failed",
                message: "Could not encode helper request."
            )
        }
        defer { MemoryScrub.zero(&payloadData) }

        do {
            try process.run()
        } catch {
            return HelperResponse(
                ok: false,
                code: "launch_failed",
                message: "Could not start helper process: \(error.localizedDescription)"
            )
        }

        do {
            try stdinPipe.fileHandleForWriting.write(contentsOf: payloadData)
            try stdinPipe.fileHandleForWriting.close()
        } catch {
            try? stdinPipe.fileHandleForWriting.close()
        }

        var stdoutData = Data()
        var stderrData = Data()
        let ioGroup = DispatchGroup()
        ioGroup.enter()
        DispatchQueue.global(qos: .userInitiated).async {
            stdoutData = stdoutPipe.fileHandleForReading.readDataToEndOfFile()
            ioGroup.leave()
        }
        ioGroup.enter()
        DispatchQueue.global(qos: .userInitiated).async {
            stderrData = stderrPipe.fileHandleForReading.readDataToEndOfFile()
            ioGroup.leave()
        }
        ioGroup.wait()
        process.waitUntilExit()

        if let decoded = try? JSONDecoder().decode(HelperResponse.self, from: stdoutData) {
            return decoded
        }

        let errMsg = String(decoding: stderrData, as: UTF8.self)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if process.terminationStatus != 0 {
            return HelperResponse(
                ok: false,
                code: "helper_exit_\(process.terminationStatus)",
                message: errMsg.isEmpty
                    ? "Privileged helper exited with status \(process.terminationStatus). Root privileges are required to modify Internet Sharing."
                    : errMsg
            )
        }

        return HelperResponse(
            ok: false,
            code: "invalid_helper_response",
            message: "Privileged helper returned an unreadable response."
        )
    }

    private func resolveHelperURL() -> URL? {
        let fm = FileManager.default
        if let override = helperPathOverride, fm.isExecutableFile(atPath: override) {
            return URL(fileURLWithPath: override)
        }
        let bundleHelper = Bundle.main.bundleURL
            .appendingPathComponent("Contents/Helpers/oneclick-hotspot-helper")
        if fm.isExecutableFile(atPath: bundleHelper.path) {
            return bundleHelper
        }
        if let execURL = Bundle.main.executableURL {
            let sibling = execURL.deletingLastPathComponent().appendingPathComponent("OneClickHotspotHelper")
            if fm.isExecutableFile(atPath: sibling.path) {
                return sibling
            }
        }
        return nil
    }

    public func readPreference(_ key: String) -> String? {
        defaults.string(forKey: "OneClickHotspot.\(key)")
    }

    public func writePreference(_ key: String, value: String?) throws {
        let fullKey = "OneClickHotspot.\(key)"
        if let value {
            defaults.set(value, forKey: fullKey)
        } else {
            defaults.removeObject(forKey: fullKey)
        }
    }

    public func log(_ message: String) {
        SupportLogger.append(directory: logDirectoryPath, message: message)
    }

    public func startMonitoringNetworkChanges(_ onChange: @escaping @Sendable () -> Void) {
        stopMonitoringNetworkChanges()
        let monitor = NWPathMonitor()
        let queue = DispatchQueue(label: "io.github.slowcooker648.OneClickHotspot.nwpath", qos: .utility)
        monitor.pathUpdateHandler = { [weak self] path in
            self?.pathLock.withLock {
                self?.isPathExpensive = path.isExpensive
                self?.isPathConstrained = path.isConstrained
                self?.pathInterfaceNames = Set(path.availableInterfaces.map(\.name))
            }
            onChange()
        }
        pathLock.withLock {
            self.pathMonitor = monitor
            self.pathQueue = queue
        }
        monitor.start(queue: queue)
    }

    public func stopMonitoringNetworkChanges() {
        let old = pathLock.withLock { () -> NWPathMonitor? in
            let m = pathMonitor
            pathMonitor = nil
            pathQueue = nil
            return m
        }
        old?.cancel()
    }

    // MARK: - Keychain (device-only, never iCloud synced)

    private func loadKeychainPassphrase() -> String? {
        let query: [CFString: Any] = [
            kSecClass: kSecClassGenericPassword,
            kSecAttrService: SharingConstants.keychainService,
            kSecAttrAccount: SharingConstants.keychainAccount,
            kSecReturnData: true,
            kSecMatchLimit: kSecMatchLimitOne,
        ]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        guard status == errSecSuccess, var data = item as? Data else {
            return nil
        }
        defer { MemoryScrub.zero(&data) }
        return String(decoding: data, as: UTF8.self)
    }

    private func saveKeychainPassphrase(_ passphrase: String) throws {
        var data = Data(passphrase.utf8)
        defer { MemoryScrub.zero(&data) }

        let baseQuery: [CFString: Any] = [
            kSecClass: kSecClassGenericPassword,
            kSecAttrService: SharingConstants.keychainService,
            kSecAttrAccount: SharingConstants.keychainAccount,
        ]

        let updateAttrs: [CFString: Any] = [
            kSecValueData: data,
            kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]

        let updateStatus = SecItemUpdate(baseQuery as CFDictionary, updateAttrs as CFDictionary)
        if updateStatus == errSecSuccess {
            return
        }
        if updateStatus == errSecItemNotFound {
            var addQuery = baseQuery
            addQuery[kSecValueData] = data
            addQuery[kSecAttrAccessible] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
            let addStatus = SecItemAdd(addQuery as CFDictionary, nil)
            guard addStatus == errSecSuccess else {
                throw NSError(domain: NSOSStatusErrorDomain, code: Int(addStatus))
            }
            return
        }
        throw NSError(domain: NSOSStatusErrorDomain, code: Int(updateStatus))
    }

    // MARK: - Read-only command helper & deterministic parsers

    private func runReadOnlyCommand(_ path: String, arguments: [String]) -> String {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        let out = Pipe()
        process.standardOutput = out
        process.standardError = FileHandle.nullDevice
        do {
            try process.run()
        } catch {
            return ""
        }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return String(decoding: data, as: UTF8.self)
    }

    public static func classifyInterface(bsd: String, scType: String, displayName: String) -> InterfaceKind {
        let lowerName = displayName.lowercased()
        if scType == (kSCNetworkInterfaceTypeIEEE80211 as String) || lowerName.contains("wi-fi") {
            return .wifi
        }
        if lowerName.contains("iphone usb") || lowerName.contains("ipad usb") || lowerName.contains("usb tether") {
            return .usbTether
        }
        if lowerName.contains("thunderbolt") {
            return .thunderbolt
        }
        if scType == "WWAN" || scType == "Cellular" || lowerName.contains("cellular") {
            return .cellular
        }
        if scType == (kSCNetworkInterfaceTypeEthernet as String)
            || lowerName.contains("ethernet")
            || lowerName.contains("lan")
            || lowerName.contains("usb") {
            return .ethernet
        }
        return .other
    }

    public struct InterfaceIPv4: Equatable, Sendable {
        public let ip: String
        public let mask: String

        public init(ip: String, mask: String) {
            self.ip = ip
            self.mask = mask
        }
    }

    /// Parses macOS `ifconfig` output into `[bsdName: InterfaceIPv4]`.
    public static func parseIfconfigIPv4(_ output: String) -> [String: InterfaceIPv4] {
        var result: [String: InterfaceIPv4] = [:]
        var currentIface: String?

        for rawLine in output.split(whereSeparator: \.isNewline) {
            let line = String(rawLine)
            if !line.hasPrefix("\t") && !line.hasPrefix(" "), let colon = line.firstIndex(of: ":") {
                currentIface = String(line[..<colon])
                continue
            }
            guard let iface = currentIface else { continue }
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            guard trimmed.hasPrefix("inet ") else { continue }
            let tokens = trimmed.split(whereSeparator: { $0.isWhitespace }).map(String.init)
            guard tokens.count >= 2 else { continue }
            let ip = tokens[1]
            var mask = "255.255.255.0"
            if let maskIdx = tokens.firstIndex(of: "netmask"), maskIdx + 1 < tokens.count {
                let rawMask = tokens[maskIdx + 1]
                if rawMask.lowercased().hasPrefix("0x"),
                   let hex = UInt32(rawMask.dropFirst(2), radix: 16) {
                    mask = "\((hex >> 24) & 0xFF).\((hex >> 16) & 0xFF).\((hex >> 8) & 0xFF).\(hex & 0xFF)"
                } else {
                    mask = rawMask
                }
            }
            if result[iface] == nil {
                result[iface] = InterfaceIPv4(ip: ip, mask: mask)
            }
        }
        return result
    }

    public static func ipv4Cidr(ip: String, mask: String) -> String? {
        let parts = mask.split(separator: ".").compactMap { UInt32($0) }
        guard parts.count == 4 else { return nil }
        let value = (parts[0] << 24) | (parts[1] << 16) | (parts[2] << 8) | parts[3]
        let prefix = value.nonzeroBitCount
        return "\(ip)/\(prefix)"
    }

    /// Parses macOS `netstat -rn -f inet` output into `[RouteInfo]`.
    public static func parseNetstatRoutes(_ output: String) -> [RouteInfo] {
        var routes: [RouteInfo] = []
        let vpnPrefixes = ["utun", "ipsec", "ppp", "wg", "tun", "tap"]

        for rawLine in output.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !line.isEmpty else { continue }
            if line.hasPrefix("Routing") || line.hasPrefix("Internet") || line.hasPrefix("Destination") {
                continue
            }
            let cols = line.split(whereSeparator: { $0.isWhitespace }).map(String.init)
            guard cols.count >= 4 else { continue }
            let dest = cols[0]
            let gateway = cols[1]
            let netif = cols[3]
            let isDefault = (dest == "default" || dest == "0.0.0.0/0")
            let isVpn = vpnPrefixes.contains { netif.hasPrefix($0) }
            routes.append(RouteInfo(
                destination: normalizeNetstatDestination(dest),
                gateway: gateway,
                interfaceName: netif,
                isDefault: isDefault,
                isVpn: isVpn
            ))
        }
        return routes
    }

    private static func normalizeNetstatDestination(_ dest: String) -> String {
        if dest == "default" { return "0.0.0.0/0" }
        guard let slash = dest.firstIndex(of: "/") else { return dest }
        let prefix = String(dest[dest.index(after: slash)...])
        let rawNet = String(dest[..<slash])
        var octets = rawNet.split(separator: ".").map(String.init)
        while octets.count < 4 {
            octets.append("0")
        }
        return "\(octets.prefix(4).joined(separator: "."))/\(prefix)"
    }

    public static func parseLaunchctlPrint(label: String, output: String) -> LaunchdServiceStatus {
        guard !output.isEmpty else {
            return LaunchdServiceStatus(label: label, loaded: false, running: false)
        }
        let lower = output.lowercased()
        let loaded = !lower.contains("could not find service")
        let running = lower.contains("state = running")
        var pid: Int?
        var lastExit: Int?

        for rawLine in output.split(whereSeparator: \.isNewline) {
            let trimmed = rawLine.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("pid = ") {
                pid = Int(trimmed.dropFirst("pid = ".count).trimmingCharacters(in: .whitespaces))
            } else if trimmed.hasPrefix("last exit code = ") {
                let val = trimmed.dropFirst("last exit code = ".count).trimmingCharacters(in: .whitespaces)
                lastExit = Int(val)
            }
        }
        return LaunchdServiceStatus(
            label: label,
            loaded: loaded,
            running: running || (pid != nil && pid! > 0),
            pid: pid,
            lastExitCode: lastExit
        )
    }
}
#endif
