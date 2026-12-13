import Darwin
import Foundation

public enum LocalCommandProtocol {
    public static let cmdOn: UInt8 = 1
    public static let cmdOff: UInt8 = 2
    public static let cmdToggle: UInt8 = 3
    public static let cmdShow: UInt8 = 4

    public static let replyOk: UInt8 = 0
    public static let replyMetered: UInt8 = 4
    public static let replyBusy: UInt8 = 5
    public static let replyFailed: UInt8 = 6

    public static let defaultCommandTimeoutMs = 30_000

    public static func isValidCommand(_ cmd: UInt8) -> Bool {
        cmd == cmdOn || cmd == cmdOff || cmd == cmdToggle || cmd == cmdShow
    }

    public static func defaultSocketPath() -> String {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let dir = (home as NSString).appendingPathComponent("Library/Application Support/OneClickHotspot")
        return (dir as NSString).appendingPathComponent("control.sock")
    }
}

public enum IpcError: Error, Equatable, CustomStringConvertible {
    case refusedAsRoot
    case invalidSocketPath
    case symlinkDetected
    case insecureDirectory
    case socketFailed(Int32)
    case bindFailed(Int32)
    case listenFailed(Int32)

    public var description: String {
        switch self {
        case .refusedAsRoot:
            return "Refusing to listen on user IPC socket as root (uid 0)."
        case .invalidSocketPath:
            return "Unix domain socket path is empty or exceeds sockaddr_un limit."
        case .symlinkDetected:
            return "Refusing to use IPC directory or socket that is a symbolic link."
        case .insecureDirectory:
            return "IPC directory is not owned by the current user or cannot be locked to 0700."
        case .socketFailed(let err):
            return "socket() failed with errno \(err)."
        case .bindFailed(let err):
            return "bind() failed with errno \(err)."
        case .listenFailed(let err):
            return "listen() failed with errno \(err)."
        }
    }
}

/// Owner-only Unix domain socket server (`0700` dir, `0600` socket, `getpeereid` UID verification).
/// Refuses to listen when running as root (`uid == 0` or `euid == 0`).
public final class LocalCommandSocket: @unchecked Sendable {
    public typealias CommandHandler = @Sendable (UInt8) -> UInt8

    public let socketPath: String
    private let listenFd: Int32
    private let handler: CommandHandler
    private let lock = NSLock()
    private var stopped = false
    private let queue = DispatchQueue(label: "io.github.slowcooker648.OneClickHotspot.ipc", qos: .utility)

    private init(socketPath: String, listenFd: Int32, handler: @escaping CommandHandler) {
        self.socketPath = socketPath
        self.listenFd = listenFd
        self.handler = handler
    }

    public static func start(
        at socketPath: String = LocalCommandProtocol.defaultSocketPath(),
        handler: @escaping CommandHandler
    ) throws -> LocalCommandSocket {
        guard getuid() != 0 && geteuid() != 0 else {
            throw IpcError.refusedAsRoot
        }

        let pathBytes = Array(socketPath.utf8)
        let maxSunPath = MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1
        guard !pathBytes.isEmpty, pathBytes.count <= maxSunPath else {
            throw IpcError.invalidSocketPath
        }

        let directory = (socketPath as NSString).deletingLastPathComponent
        guard !directory.isEmpty else {
            throw IpcError.invalidSocketPath
        }
        try prepareSecureDirectory(directory)

        // Refuse symlink at socket path; remove stale socket file if owned by current user.
        var st = stat()
        if lstat(socketPath, &st) == 0 {
            if (st.st_mode & S_IFMT) == S_IFLNK {
                throw IpcError.symlinkDetected
            }
            if st.st_uid != getuid() {
                throw IpcError.insecureDirectory
            }
            _ = unlink(socketPath)
        }

        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else {
            throw IpcError.socketFailed(errno)
        }

        var noSigPipe: Int32 = 1
        _ = setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        var addr = makeSockAddrUn(pathBytes: pathBytes)
        let oldMask = umask(0o177)
        let bindResult = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                bind(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        _ = umask(oldMask)

        guard bindResult == 0 else {
            let err = errno
            close(fd)
            throw IpcError.bindFailed(err)
        }

        _ = chmod(socketPath, 0o600)

        guard listen(fd, 4) == 0 else {
            let err = errno
            close(fd)
            _ = unlink(socketPath)
            throw IpcError.listenFailed(err)
        }

        let server = LocalCommandSocket(socketPath: socketPath, listenFd: fd, handler: handler)
        server.startAcceptLoop()
        return server
    }

    private static func prepareSecureDirectory(_ directory: String) throws {
        var st = stat()
        if lstat(directory, &st) == 0 {
            if (st.st_mode & S_IFMT) == S_IFLNK {
                throw IpcError.symlinkDetected
            }
            if (st.st_mode & S_IFMT) != S_IFDIR || st.st_uid != getuid() {
                throw IpcError.insecureDirectory
            }
            if chmod(directory, 0o700) != 0 {
                throw IpcError.insecureDirectory
            }
            return
        }

        do {
            try FileManager.default.createDirectory(
                atPath: directory,
                withIntermediateDirectories: true,
                attributes: [.posixPermissions: 0o700]
            )
        } catch {
            throw IpcError.insecureDirectory
        }

        guard lstat(directory, &st) == 0,
              (st.st_mode & S_IFMT) == S_IFDIR,
              st.st_uid == getuid() else {
            throw IpcError.insecureDirectory
        }
        _ = chmod(directory, 0o700)
    }

    private func startAcceptLoop() {
        let fd = listenFd
        let expectedUid = getuid()
        let callback = handler

        queue.async { [weak self] in
            while let self, !self.isStopped {
                var clientAddr = sockaddr_storage()
                var clientLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
                let clientFd = withUnsafeMutablePointer(to: &clientAddr) { ptr in
                    ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                        accept(fd, sockPtr, &clientLen)
                    }
                }
                if clientFd < 0 {
                    if errno == EINTR { continue }
                    break
                }
                self.handleClient(clientFd: clientFd, expectedUid: expectedUid, callback: callback)
            }
        }
    }

    private func handleClient(clientFd: Int32, expectedUid: uid_t, callback: CommandHandler) {
        defer { close(clientFd) }

        var noSigPipe: Int32 = 1
        _ = setsockopt(clientFd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        // Verify peer UID via getpeereid before reading any command byte.
        var peerUid: uid_t = 0
        var peerGid: gid_t = 0
        guard getpeereid(clientFd, &peerUid, &peerGid) == 0, peerUid == expectedUid else {
            return
        }

        Self.setTimeouts(fd: clientFd, readMs: 1_000, writeMs: 2_000)

        var cmd: UInt8 = 0
        let readCount = read(clientFd, &cmd, 1)
        guard readCount == 1 else { return }

        var reply: UInt8 = LocalCommandProtocol.replyFailed
        if LocalCommandProtocol.isValidCommand(cmd) {
            reply = callback(cmd)
        }

        _ = write(clientFd, &reply, 1)
    }

    private var isStopped: Bool {
        lock.withLock { stopped }
    }

    public func stop() {
        let shouldClose = lock.withLock { () -> Bool in
            if stopped { return false }
            stopped = true
            return true
        }
        guard shouldClose else { return }
        _ = shutdown(listenFd, SHUT_RDWR)
        close(listenFd)
        _ = unlink(socketPath)
    }

    deinit {
        stop()
    }

    /// Sends a single command byte to a running user instance and returns the reply byte,
    /// or `nil` if no server is listening at `socketPath`.
    public static func send(
        command: UInt8,
        to socketPath: String = LocalCommandProtocol.defaultSocketPath(),
        timeoutMs: Int = LocalCommandProtocol.defaultCommandTimeoutMs
    ) -> UInt8? {
        let pathBytes = Array(socketPath.utf8)
        let maxSunPath = MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1
        guard !pathBytes.isEmpty, pathBytes.count <= maxSunPath else { return nil }

        var st = stat()
        guard lstat(socketPath, &st) == 0 else { return nil }
        guard (st.st_mode & S_IFMT) == S_IFSOCK else { return nil }
        guard st.st_uid == getuid() else { return LocalCommandProtocol.replyBusy }

        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }

        var noSigPipe: Int32 = 1
        _ = setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
        let clampedTimeout = max(100, timeoutMs)
        setTimeouts(fd: fd, readMs: clampedTimeout, writeMs: min(clampedTimeout, 3_000))

        var addr = makeSockAddrUn(pathBytes: pathBytes)
        let connectResult = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                connect(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard connectResult == 0 else {
            return nil
        }

        // Verify server peer UID as well.
        var peerUid: uid_t = 0
        var peerGid: gid_t = 0
        guard getpeereid(fd, &peerUid, &peerGid) == 0, peerUid == getuid() else {
            return LocalCommandProtocol.replyBusy
        }

        var req = command
        guard write(fd, &req, 1) == 1 else {
            return LocalCommandProtocol.replyBusy
        }

        var reply: UInt8 = LocalCommandProtocol.replyFailed
        let n = read(fd, &reply, 1)
        if n == 1 {
            return reply
        }
        return errno == EAGAIN || errno == EWOULDBLOCK
            ? LocalCommandProtocol.replyBusy
            : LocalCommandProtocol.replyFailed
    }

    private static func makeSockAddrUn(pathBytes: [UInt8]) -> sockaddr_un {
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

    private static func setTimeouts(fd: Int32, readMs: Int, writeMs: Int) {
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
}
