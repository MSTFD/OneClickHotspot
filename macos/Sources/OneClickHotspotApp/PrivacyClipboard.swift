import AppKit
import Foundation

/// Copies secrets to `NSPasteboard.general` marked as both Concealed and Transient,
/// and clears them automatically after 60 seconds (or on sleep/quit) if unchanged.
@MainActor
final class PrivacyClipboard {
    static let concealedType = NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")
    static let transientType = NSPasteboard.PasteboardType("org.nspasteboard.TransientType")
    static let autoClearSeconds: TimeInterval = 60.0

    private var ownedChangeCount: Int?
    private var clearTimer: Timer?

    func copySecret(_ secret: String) {
        guard !secret.isEmpty else { return }
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.declareTypes([.string, Self.concealedType, Self.transientType], owner: nil)
        pasteboard.setString(secret, forType: .string)
        pasteboard.setData(Data(), forType: Self.concealedType)
        pasteboard.setData(Data(), forType: Self.transientType)

        ownedChangeCount = pasteboard.changeCount
        clearTimer?.invalidate()
        clearTimer = Timer.scheduledTimer(
            withTimeInterval: Self.autoClearSeconds,
            repeats: false
        ) { [weak self] _ in
            Task { @MainActor in
                self?.clearIfOwned()
            }
        }
    }

    func clearIfOwned() {
        clearTimer?.invalidate()
        clearTimer = nil
        guard let expected = ownedChangeCount else { return }
        ownedChangeCount = nil
        let pasteboard = NSPasteboard.general
        if pasteboard.changeCount == expected {
            pasteboard.clearContents()
        }
    }
}
