import Darwin
import Foundation
import OneClickHotspotCore
import XCTest

final class CliAndIpcTests: XCTestCase {
    func testCliArgumentParsingAndExitCodes() {
        XCTAssertEqual(CliCommand.parse([]), .gui)
        XCTAssertEqual(CliCommand.parse(["--tray"]), .tray)
        XCTAssertEqual(CliCommand.parse(["--menubar"]), .tray)
        XCTAssertEqual(CliCommand.parse(["--status"]), .status)
        XCTAssertEqual(CliCommand.parse(["--on"]), .on)
        XCTAssertEqual(CliCommand.parse(["--off"]), .off)
        XCTAssertEqual(CliCommand.parse(["--toggle"]), .toggle)
        XCTAssertEqual(CliCommand.parse(["--diagnose"]), .diagnose)
        XCTAssertEqual(CliCommand.parse(["--version"]), .version)
        XCTAssertEqual(CliCommand.parse(["--help"]), .help)
        XCTAssertEqual(CliCommand.parse(["--STATUS"]), .status)

        XCTAssertEqual(CliCommand.parse(["--bogus"]), .invalid)
        XCTAssertEqual(CliCommand.parse(["--on", "--off"]), .invalid)
        XCTAssertEqual(CliCommand.parse([""]), .invalid)

        XCTAssertEqual(CliCommand.formatStatus(status: .on, clients: 2, maxClients: 8), "state=on clients=2 max=8")
        XCTAssertEqual(CliCommand.formatStatus(status: .off, clients: -1, maxClients: 0), "state=off clients=0 max=8")
        XCTAssertEqual(CliCommand.formatStatus(status: .checking, clients: 0, maxClients: 8), "state=unknown clients=0 max=8")

        XCTAssertEqual(CliCommand.statusExitCode(for: .on), CliExit.ok)
        XCTAssertEqual(CliCommand.statusExitCode(for: .off), CliExit.off)
        XCTAssertEqual(CliCommand.statusExitCode(for: .error), CliExit.error)
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyOk), CliExit.ok)
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyMetered), CliExit.meteredConsentRequired)
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyBusy), CliExit.busyOrElevated)
        XCTAssertEqual(CliCommand.exitCode(forReply: LocalCommandProtocol.replyFailed), CliExit.failed)
    }

    func testUnixDomainSocketRoundTripPermissionsAndSymlinkRefusal() throws {
        // Skip only if running tests as root (uid 0 refuses to bind user IPC socket by design).
        if getuid() == 0 || geteuid() == 0 {
            XCTAssertThrowsError(try LocalCommandSocket.start(at: "/tmp/och-root-test.sock") { _ in 0 }) { err in
                XCTAssertEqual(err as? IpcError, .refusedAsRoot)
            }
            return
        }

        let tempDir = (NSTemporaryDirectory() as NSString)
            .appendingPathComponent("och-ipc-\(UUID().uuidString.prefix(8))")
        let sockPath = (tempDir as NSString).appendingPathComponent("control.sock")
        defer { try? FileManager.default.removeItem(atPath: tempDir) }

        let server = try LocalCommandSocket.start(at: sockPath) { cmd in
            switch cmd {
            case LocalCommandProtocol.cmdOn: return LocalCommandProtocol.replyOk
            case LocalCommandProtocol.cmdOff: return LocalCommandProtocol.replyMetered
            case LocalCommandProtocol.cmdToggle: return LocalCommandProtocol.replyBusy
            default: return LocalCommandProtocol.replyFailed
            }
        }
        defer { server.stop() }

        // Verify directory is 0700 and socket is 0600.
        var dirStat = stat()
        XCTAssertEqual(lstat(tempDir, &dirStat), 0)
        XCTAssertEqual(dirStat.st_mode & 0o777, 0o700)

        var sockStat = stat()
        XCTAssertEqual(lstat(sockPath, &sockStat), 0)
        XCTAssertEqual(sockStat.st_mode & 0o777, 0o600)

        XCTAssertEqual(LocalCommandSocket.send(command: LocalCommandProtocol.cmdOn, to: sockPath), LocalCommandProtocol.replyOk)
        XCTAssertEqual(LocalCommandSocket.send(command: LocalCommandProtocol.cmdOff, to: sockPath), LocalCommandProtocol.replyMetered)
        XCTAssertEqual(LocalCommandSocket.send(command: LocalCommandProtocol.cmdToggle, to: sockPath), LocalCommandProtocol.replyBusy)

        // Verify symlink socket directory is rejected.
        let linkDir = (NSTemporaryDirectory() as NSString)
            .appendingPathComponent("och-link-\(UUID().uuidString.prefix(8))")
        try FileManager.default.createSymbolicLink(atPath: linkDir, withDestinationPath: tempDir)
        defer { try? FileManager.default.removeItem(atPath: linkDir) }

        let linkSock = (linkDir as NSString).appendingPathComponent("control.sock")
        XCTAssertThrowsError(try LocalCommandSocket.start(at: linkSock) { _ in 0 }) { err in
            XCTAssertEqual(err as? IpcError, .symlinkDetected)
        }
    }
}
