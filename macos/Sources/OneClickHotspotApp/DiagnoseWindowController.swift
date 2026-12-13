import AppKit
import Foundation
import OneClickHotspotCore

@MainActor
final class DiagnoseWindowController: NSWindowController {
    private let platform: MacPlatform
    private let controller: MacHotspotController
    private let listStack = NSStackView()
    private let summaryLabel = NSTextField(labelWithString: "Running diagnostics...")
    private var lastChecks: [DiagnosticCheck] = []

    init(platform: MacPlatform, controller: MacHotspotController) {
        self.platform = platform
        self.controller = controller

        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 660, height: 560),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "Diagnose - One Click Hotspot"
        window.minSize = NSSize(width: 540, height: 420)
        window.isReleasedWhenClosed = false
        window.center()

        super.init(window: window)
        buildUI()
        runChecks()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    private func buildUI() {
        let root = NSView(frame: NSRect(x: 0, y: 0, width: 660, height: 560))
        root.wantsLayer = true
        root.layer?.backgroundColor = NSColor.windowBackgroundColor.cgColor

        summaryLabel.font = .boldSystemFont(ofSize: 14)
        summaryLabel.textColor = .labelColor
        summaryLabel.translatesAutoresizingMaskIntoConstraints = false

        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        scroll.drawsBackground = false
        scroll.translatesAutoresizingMaskIntoConstraints = false

        listStack.orientation = .vertical
        listStack.alignment = .leading
        listStack.spacing = 10
        listStack.edgeInsets = NSEdgeInsets(top: 8, left: 16, bottom: 8, right: 16)
        listStack.translatesAutoresizingMaskIntoConstraints = false

        let docView = NSView()
        docView.translatesAutoresizingMaskIntoConstraints = false
        docView.addSubview(listStack)
        scroll.documentView = docView

        let rerunBtn = NSButton(title: "Re-run Checks", target: self, action: #selector(rerunClicked))
        rerunBtn.bezelStyle = .rounded

        let bundleBtn = NSButton(title: "Export Support Bundle...", target: self, action: #selector(exportBundleClicked))
        bundleBtn.bezelStyle = .rounded

        let viewLogBtn = NSButton(title: "View Log", target: self, action: #selector(viewLogClicked))
        viewLogBtn.bezelStyle = .rounded

        let footer = NSStackView(views: [rerunBtn, bundleBtn, viewLogBtn])
        footer.orientation = .horizontal
        footer.spacing = 10
        footer.translatesAutoresizingMaskIntoConstraints = false

        root.addSubview(summaryLabel)
        root.addSubview(scroll)
        root.addSubview(footer)

        NSLayoutConstraint.activate([
            summaryLabel.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            summaryLabel.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            summaryLabel.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),

            scroll.topAnchor.constraint(equalTo: summaryLabel.bottomAnchor, constant: 10),
            scroll.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            scroll.bottomAnchor.constraint(equalTo: footer.topAnchor, constant: -12),

            listStack.topAnchor.constraint(equalTo: docView.topAnchor),
            listStack.leadingAnchor.constraint(equalTo: docView.leadingAnchor),
            listStack.trailingAnchor.constraint(equalTo: docView.trailingAnchor),
            listStack.bottomAnchor.constraint(equalTo: docView.bottomAnchor),
            docView.widthAnchor.constraint(equalTo: scroll.contentView.widthAnchor),

            footer.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            footer.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -14),
        ])

        let vc = NSViewController()
        vc.view = root
        contentViewController = vc
    }

    func runChecks() {
        lastChecks = MacDiagnostics.runAll(
            platform: platform,
            selectedUplinkId: controller.selectedUplinkId
        )
        if controller.helperApprovalRequired {
            lastChecks.insert(MacDiagnostics.helperApprovalCheck(approvalRequired: true), at: 0)
        }

        let fails = lastChecks.filter { $0.verdict == .fail }.count
        let warns = lastChecks.filter { $0.verdict == .warn }.count
        if fails == 0 && warns == 0 {
            summaryLabel.stringValue = "No problems found."
            platform.log("Diagnose: no problems.")
        } else {
            summaryLabel.stringValue = "Found \(fails) problem(s) and \(warns) warning(s)."
            let items = lastChecks
                .filter { $0.verdict == .fail || $0.verdict == .warn }
                .map { "\($0.verdict.label): \($0.name)" }
            platform.log("Diagnose: \(items.joined(separator: "; ")).")
        }

        for view in listStack.arrangedSubviews {
            listStack.removeArrangedSubview(view)
            view.removeFromSuperview()
        }

        for (index, check) in lastChecks.enumerated() {
            let row = buildCheckRow(check, tag: index)
            listStack.addArrangedSubview(row)
            row.widthAnchor.constraint(equalTo: listStack.widthAnchor, constant: -32).isActive = true
        }
    }

    private func buildCheckRow(_ check: DiagnosticCheck, tag: Int) -> NSView {
        let box = NSBox()
        box.boxType = .custom
        box.cornerRadius = 8
        box.borderWidth = 1
        box.borderColor = .separatorColor
        box.fillColor = .controlBackgroundColor
        box.contentViewMargins = NSSize(width: 12, height: 10)
        box.translatesAutoresizingMaskIntoConstraints = false

        let badge = NSTextField(labelWithString: check.verdict.label.uppercased())
        badge.font = .boldSystemFont(ofSize: 11)
        switch check.verdict {
        case .pass: badge.textColor = .systemGreen
        case .warn: badge.textColor = .systemOrange
        case .fail: badge.textColor = .systemRed
        case .cantCheck, .skipped: badge.textColor = .secondaryLabelColor
        }

        let title = NSTextField(labelWithString: check.name)
        title.font = .boldSystemFont(ofSize: 13)
        title.textColor = .labelColor

        let header = NSStackView(views: [badge, title])
        header.orientation = .horizontal
        header.spacing = 8

        let detail = NSTextField(wrappingLabelWithString: check.detail)
        detail.font = .systemFont(ofSize: 12)
        detail.textColor = .secondaryLabelColor

        var views: [NSView] = [header, detail]
        if let actionTitle = check.actionTitle {
            let btn = NSButton(title: actionTitle, target: self, action: #selector(checkActionClicked(_:)))
            btn.bezelStyle = .rounded
            btn.tag = tag
            views.append(btn)
        }

        let vStack = NSStackView(views: views)
        vStack.orientation = .vertical
        vStack.alignment = .leading
        vStack.spacing = 6
        vStack.translatesAutoresizingMaskIntoConstraints = false

        if let container = box.contentView {
            container.addSubview(vStack)
            NSLayoutConstraint.activate([
                vStack.topAnchor.constraint(equalTo: container.topAnchor),
                vStack.bottomAnchor.constraint(equalTo: container.bottomAnchor),
                vStack.leadingAnchor.constraint(equalTo: container.leadingAnchor),
                vStack.trailingAnchor.constraint(equalTo: container.trailingAnchor),
            ])
        }
        return box
    }

    @objc private func rerunClicked() {
        runChecks()
    }

    @objc private func checkActionClicked(_ sender: NSButton) {
        let idx = sender.tag
        guard idx >= 0 && idx < lastChecks.count else { return }
        let check = lastChecks[idx]

        if check.repairAction == .repairNat {
            Task {
                let res = await controller.repairNat()
                let alert = NSAlert()
                alert.messageText = res.ok ? "NAT Repaired" : "Repair Failed"
                alert.informativeText = res.message
                alert.runModal()
                runChecks()
            }
            return
        }

        if let urlStr = check.settingsURL, let url = URL(string: urlStr) {
            NSWorkspace.shared.open(url)
        }
    }

    @objc private func exportBundleClicked() {
        let panel = NSSavePanel()
        panel.title = "Export Support Bundle"
        panel.nameFieldStringValue = "OneClickHotspot-support.zip"
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url else { return }

        do {
            try SupportBundleWriter.writeBundle(
                to: url.path,
                platform: platform,
                checks: lastChecks
            )
            let alert = NSAlert()
            alert.messageText = "Support Bundle Saved"
            alert.informativeText = "Redacted diagnostics and logs were saved to \(url.lastPathComponent)."
            alert.runModal()
        } catch {
            let alert = NSAlert()
            alert.messageText = "Export Failed"
            alert.informativeText = "\(error)"
            alert.alertStyle = .warning
            alert.runModal()
        }
    }

    @objc private func viewLogClicked() {
        let logPath = (platform.logDirectoryPath as NSString)
            .appendingPathComponent(SupportLogConstants.logName)
        guard !SupportLogger.isSymlink(logPath),
              FileManager.default.fileExists(atPath: logPath) else {
            let alert = NSAlert()
            alert.messageText = "No Log File Yet"
            alert.informativeText = "The log file will appear at \(logPath) once events are recorded."
            alert.runModal()
            return
        }
        NSWorkspace.shared.open(URL(fileURLWithPath: logPath))
    }
}
