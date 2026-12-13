import AppKit
import CoreGraphics
import Foundation
import OneClickHotspotCore

enum QrImageRenderer {
    /// Renders a Wi-Fi QR code into a `CGImage` from Rust-generated BGRA bytes.
    /// The `CGDataProvider` retains the underlying `Data`, whose custom deallocator
    /// scrubs the pixel buffer with `memset_s` once the image is discarded.
    static func makeWifiQrImage(
        ssid: String,
        passphrase: String,
        sae: Bool,
        pixels: Int = 220
    ) throws -> NSImage {
        let (side, bgra) = try HotspotCoreBridge.renderWifiQrBgra(
            ssid: ssid,
            passphrase: passphrase,
            sae: sae,
            pixels: pixels
        )
        guard let provider = CGDataProvider(data: bgra as CFData) else {
            throw HotspotCoreBridge.Failure.native(-31)
        }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(
            rawValue: CGBitmapInfo.byteOrder32Little.rawValue
                | CGImageAlphaInfo.premultipliedFirst.rawValue
        )
        guard let cgImage = CGImage(
            width: side,
            height: side,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: side * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: false,
            intent: .defaultIntent
        ) else {
            throw HotspotCoreBridge.Failure.native(-31)
        }
        return NSImage(cgImage: cgImage, size: NSSize(width: side, height: side))
    }
}
