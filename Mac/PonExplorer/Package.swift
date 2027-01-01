// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "PonExplorer",
    platforms: [.macOS(.v14)],
    targets: [
        .executableTarget(name: "PonExplorer", path: "Sources/PonExplorer"),
        .testTarget(name: "PonExplorerTests", dependencies: ["PonExplorer"], path: "Tests/PonExplorerTests"),
    ]
)
