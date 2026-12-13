import AppKit
import Foundation
import OneClickHotspotCore

private func writeStdout(_ line: String) {
    FileHandle.standardOutput.write(Data((line + "\n").utf8))
}

private func writeStderr(_ line: String) {
    FileHandle.standardError.write(Data((line + "\n").utf8))
}

private final class HeadlessResultBox: @unchecked Sendable {
    private let lock = NSLock()
    private var _reply: UInt8 = LocalCommandProtocol.replyFailed
    private var _reason: String?

    func set(reply: UInt8, reason: String?) {
        lock.withLock {
            _reply = reply
            _reason = reason
        }
    }

    func get() -> (UInt8, String?) {
        lock.withLock { (_reply, _reason) }
    }
}

private func runHeadlessCli(command: UInt8) -> Int32 {
    // Prefer delegating to an already-running user instance via owner-only Unix socket.
    if let reply = LocalCommandSocket.send(command: command) {
        let exitCode = CliCommand.exitCode(forReply: reply)
        if exitCode != CliExit.ok {
            writeStderr(CliCommand.errorMessage(forReply: reply))
        }
        return exitCode
    }

    let sem = DispatchSemaphore(value: 0)
    let box = HeadlessResultBox()

    Task.detached {
        let platform = SystemMacPlatform()
        let controller = MacHotspotController(platform: platform)
        controller.interactive = false
        let reply = await controller.runHeadlessCommand(command)
        box.set(reply: reply, reason: controller.message)
        sem.signal()
    }
    _ = sem.wait(timeout: .now() + .seconds(35))

    let (reply, reason) = box.get()
    let exitCode = CliCommand.exitCode(forReply: reply)
    if exitCode != CliExit.ok {
        writeStderr(CliCommand.errorMessage(forReply: reply, fallbackReason: reason))
    }
    return exitCode
}

// Filter out macOS LaunchServices -psn_* argument when launched from Finder.
let rawArgs = Array(CommandLine.arguments.dropFirst())
let filteredArgs = rawArgs.filter { !$0.hasPrefix("-psn_") }
let action = CliCommand.parse(filteredArgs)

switch action {
case .invalid:
    writeStderr(CliCommand.usageText)
    exit(CliExit.invalidArgs)

case .help:
    writeStdout(CliCommand.usageText)
    exit(CliExit.ok)

case .version:
    writeStdout(CliCommand.versionText)
    exit(CliExit.ok)

case .status:
    let platform = SystemMacPlatform()
    let info = platform.readTetherInfo()
    let status: HotspotStatus
    switch info.state {
    case .on: status = .on
    case .off: status = .off
    case .transition: status = .starting
    case .unknown: status = .checking
    }
    writeStdout(CliCommand.formatStatus(status: status, clients: info.clients, maxClients: info.maxClients))
    exit(CliCommand.statusExitCode(for: status))

case .diagnose:
    let platform = SystemMacPlatform()
    let checks = MacDiagnostics.runAll(platform: platform)
    for check in checks {
        writeStdout("[\(check.verdict.label)] \(check.name): \(check.detail)")
    }
    let hasFailure = checks.contains { $0.verdict == .fail }
    exit(hasFailure ? CliExit.error : CliExit.ok)

case .on:
    exit(runHeadlessCli(command: LocalCommandProtocol.cmdOn))

case .off:
    exit(runHeadlessCli(command: LocalCommandProtocol.cmdOff))

case .toggle:
    exit(runHeadlessCli(command: LocalCommandProtocol.cmdToggle))

case .gui, .tray:
    // If another instance is already listening, ask it to show its window (for GUI) and exit cleanly.
    if action == .gui, LocalCommandSocket.send(command: LocalCommandProtocol.cmdShow, timeoutMs: 1_500) != nil {
        exit(CliExit.ok)
    }

    MainActor.assumeIsolated {
        let app = NSApplication.shared
        app.setActivationPolicy(action == .tray ? .accessory : .regular)
        let delegate = AppDelegate(startInMenuBarOnly: action == .tray)
        withExtendedLifetime(delegate) {
            app.delegate = delegate
            app.run()
        }
    }
}
