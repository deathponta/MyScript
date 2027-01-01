import AppKit

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var ready = false
    private var requested: [String] = []

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.mainMenu = makeMenu()
        ready = true
        let asked = requested + CommandLine.arguments.dropFirst().filter { !$0.hasPrefix("-") }.prefix(1)
        _ = Browser(startFolder: asked.first)
        asked.dropFirst().forEach(open)
        DispatchQueue.global(qos: .utility).async { ThumbnailCache.collect() }
        NSApp.activate(ignoringOtherApps: true)
    }

    // Finder から、フォルダをアプリの絵へ落とした時
    func application(_ application: NSApplication, open urls: [URL]) {
        let folders = urls.map(\.path).filter(directoryExists)
        if ready { folders.forEach(open) } else { requested += folders }
    }

    private func open(_ folder: String) {
        if let browser = Browser.all.first(where: { $0.window.isKeyWindow }) ?? Browser.all.first { browser.openTab(folder, show: true) }
        else { _ = Browser(startFolder: folder) }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
    func applicationSupportsSecureRestorableState(_ app: NSApplication) -> Bool { true }

    // ⌘Q では窓の「閉じる」が呼ばれない。一番手前の窓を最後に書く
    func applicationWillTerminate(_ notification: Notification) {
        let front = NSApp.orderedWindows.compactMap { ($0 as? BrowserWindow)?.browser }
        let hidden = Browser.all.filter { browser in !front.contains { $0 === browser } }
        for browser in hidden + front.reversed() where !browser.tabs.isEmpty { browser.window.close() }
    }

    private func makeMenu() -> NSMenu {
        func item(_ title: String, _ action: Selector, _ key: String = "", _ keys: NSEvent.ModifierFlags = .command) -> NSMenuItem {
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.keyEquivalentModifierMask = keys
            return item
        }
        func menu(_ title: String, _ items: [NSMenuItem]) -> NSMenuItem {
            let holder = NSMenuItem()
            holder.submenu = NSMenu(title: title)
            items.forEach { holder.submenu?.addItem($0) }
            return holder
        }
        let bar = NSMenu()
        bar.addItem(menu("PonExplorer", [
            item("PonExplorer を隠す", #selector(NSApplication.hide(_:)), "h"),
            item("ほかを隠す", #selector(NSApplication.hideOtherApplications(_:)), "h", [.command, .option]),
            .separator(),
            item("PonExplorer を終了", #selector(NSApplication.terminate(_:)), "q"),
        ]))
        bar.addItem(menu("編集", [
            item("取り消す", Selector(("undo:")), "z"),
            item("やり直す", Selector(("redo:")), "z", [.command, .shift]),
            .separator(),
            item("カット", #selector(NSText.cut(_:)), "x"),
            item("コピー", #selector(NSText.copy(_:)), "c"),
            item("ペースト", #selector(NSText.paste(_:)), "v"),
            item("すべてを選択", #selector(NSText.selectAll(_:)), "a"),
        ]))
        let windows = menu("ウインドウ", [
            item("しまう", #selector(NSWindow.performMiniaturize(_:)), "m"),
            item("拡大／縮小", #selector(NSWindow.performZoom(_:))),
        ])
        bar.addItem(windows)
        NSApp.windowsMenu = windows.submenu
        return bar
    }
}

// テストから読み込まれた時は、ここは動かない
let app = NSApplication.shared
let delegate = MainActor.assumeIsolated { AppDelegate() }
app.delegate = delegate
app.setActivationPolicy(.regular)
app.run()
