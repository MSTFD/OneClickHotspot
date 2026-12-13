// swift-tools-version: 5.9
import PackageDescription
import Foundation

let base = URL(fileURLWithPath: Context.packageDirectory, isDirectory: true)
let directory = ProcessInfo.processInfo.environment["HOTSPOT_CORE_LIB_DIR"] ?? "../native/target/release"
let archive = URL(fileURLWithPath: directory, isDirectory: true, relativeTo: base)
    .appendingPathComponent("libhotspot_core.a").standardizedFileURL.path

// Name the archive explicitly so an adjacent Cargo cdylib can never win -l resolution.
let rust: [LinkerSetting] = [.unsafeFlags([archive])]
let package = Package(
    name: "OneClickHotspot",
    platforms: [.macOS(.v13)],
    products: [
        .executable(name: "OneClickHotspotApp", targets: ["OneClickHotspotApp"]),
        .executable(name: "OneClickHotspotHelper", targets: ["OneClickHotspotHelper"])
    ],
    targets: [
        .systemLibrary(name: "CHotspotCore"),
        .target(name: "SharingConfiguration", dependencies: ["CHotspotCore"],
                linkerSettings: [.linkedFramework("Security"), .linkedFramework("SystemConfiguration")]),
        .target(name: "OneClickHotspotCore", dependencies: ["CHotspotCore", "SharingConfiguration"],
                linkerSettings: ["Foundation", "CoreWLAN", "SystemConfiguration", "Network",
                                 "Security", "CoreGraphics", "ServiceManagement"].map { .linkedFramework($0) }),
        .executableTarget(name: "OneClickHotspotApp", dependencies: ["OneClickHotspotCore"],
                          linkerSettings: rust + [.linkedFramework("AppKit"), .linkedFramework("ServiceManagement"),
                                                   .linkedFramework("UserNotifications"), .linkedFramework("CoreGraphics")]),
        .executableTarget(name: "OneClickHotspotHelper", dependencies: ["SharingConfiguration", "CHotspotCore"],
                          linkerSettings: rust + [.linkedFramework("Security")]),
        .testTarget(name: "OneClickHotspotCoreTests", dependencies: ["OneClickHotspotCore", "SharingConfiguration"],
                    linkerSettings: rust)
    ]
)
