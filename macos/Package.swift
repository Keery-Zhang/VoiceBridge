// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "VoiceBridge",
    platforms: [.macOS(.v14)],
    targets: [.executableTarget(name: "VoiceBridge")]
)
