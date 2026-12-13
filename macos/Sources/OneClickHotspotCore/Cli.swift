import Foundation
import SharingConfiguration

public enum CliExit {
    public static let ok: Int32 = 0
    public static let error: Int32 = 1
    public static let invalidArgs: Int32 = 2
    public static let off: Int32 = 3
    public static let meteredConsentRequired: Int32 = 4
    public static let busyOrElevated: Int32 = 5
    public static let failed: Int32 = 6
}

public enum CliAction: Equatable, Sendable {
    case gui
    case tray
    case status
    case on
    case off
    case toggle
    case diagnose
    case version
    case help
    case invalid
}

public enum CliCommand {
    public static let maxArgs = 32
    public static let defaultMaxClients = SharingConstants.defaultMaxClients

    public static let usageText = """
    Usage: OneClickHotspotApp [--tray | --menubar | --status | --on | --off | --toggle | --diagnose | --version | --help]
    """

    public static let versionText = "One Click Hotspot \(SharingConstants.appVersion) (macOS)"

    /// Parses command-line arguments (excluding argv[0]).
    /// Matches Windows `CliCommand.Parse` strictness: unknown or extra arguments return `.invalid` (exit 2).
    public static func parse(_ args: [String]) -> CliAction {
        if args.isEmpty {
            return .gui
        }
        if args.count > maxArgs {
            return .invalid
        }
        for arg in args {
            if arg.isEmpty {
                return .invalid
            }
        }
        if args.count != 1 {
            return .invalid
        }

        switch args[0].lowercased() {
        case "--tray", "--menubar":
            return .tray
        case "--status":
            return .status
        case "--on":
            return .on
        case "--off":
            return .off
        case "--toggle":
            return .toggle
        case "--diagnose":
            return .diagnose
        case "--version":
            return .version
        case "--help":
            return .help
        default:
            return .invalid
        }
    }

    /// Formats the exact machine-readable status line matching Windows:
    /// `state=<on|off|starting|stopping|error|unknown> clients=<n> max=<m>`
    public static func formatStatus(
        status: HotspotStatus,
        clients: Int,
        maxClients: Int
    ) -> String {
        let safeClients = max(0, clients)
        let safeMax = maxClients > 0 ? maxClients : defaultMaxClients
        return "state=\(status.cliStateName) clients=\(safeClients) max=\(safeMax)"
    }

    public static func statusExitCode(for status: HotspotStatus) -> Int32 {
        switch status {
        case .on:
            return CliExit.ok
        case .off:
            return CliExit.off
        case .starting, .stopping, .error, .checking:
            return CliExit.error
        }
    }

    public static func exitCode(forReply reply: UInt8) -> Int32 {
        switch reply {
        case LocalCommandProtocol.replyOk:
            return CliExit.ok
        case LocalCommandProtocol.replyMetered:
            return CliExit.meteredConsentRequired
        case LocalCommandProtocol.replyBusy:
            return CliExit.busyOrElevated
        default:
            return CliExit.failed
        }
    }

    public static func errorMessage(forReply reply: UInt8, fallbackReason: String? = nil) -> String {
        switch reply {
        case LocalCommandProtocol.replyOk:
            return ""
        case LocalCommandProtocol.replyMetered:
            return "Turn on in the app window to confirm data cost on a metered or Low Data Mode connection."
        case LocalCommandProtocol.replyBusy:
            return "The hotspot is busy or controlled by an elevated instance."
        default:
            if let reason = fallbackReason, !reason.isEmpty {
                return reason
            }
            return "The hotspot command failed."
        }
    }
}
