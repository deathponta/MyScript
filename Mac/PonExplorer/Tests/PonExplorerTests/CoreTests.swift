import AppKit
import XCTest
@testable import PonExplorer

@MainActor
final class CoreTests: XCTestCase {
    private static let data = NSTemporaryDirectory() + "PonExplorerTests-data-" + UUID().uuidString
    private var folder = ""

    override class func setUp() {
        // 設定は 1 度だけ場所を決めるので、最初に差し替える
        try? FileManager.default.createDirectory(atPath: data, withIntermediateDirectories: true)
        setenv("PONEXPLORER_DATA", data, 1)
    }

    override func setUp() async throws {
        folder = Entry.realPath(NSTemporaryDirectory()) + "/PonExplorerTests-" + UUID().uuidString
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
    }

    override func tearDown() async throws { try? FileManager.default.removeItem(atPath: folder) }

    private func path(_ name: String) -> String { PathText.join(folder, name) }

    @discardableResult
    private func write(_ name: String, _ text: String = "x") throws -> String {
        try text.write(toFile: path(name), atomically: true, encoding: .utf8)
        return path(name)
    }

    private func makeFolder(_ name: String) throws { try FileManager.default.createDirectory(atPath: path(name), withIntermediateDirectories: true) }

    private func until(_ what: String, _ seconds: Double = 10, _ done: () -> Bool) async {
        let limit = Date().addingTimeInterval(seconds)
        while !done() && Date() < limit { try? await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertTrue(done(), what)
    }

    func testPaths() {
        XCTAssertEqual(PathText.normalize("\"/Users/a/../b/\"\n", currentFolder: "/"), "/Users/b")
        XCTAssertEqual(PathText.normalize("../x", currentFolder: "/a/b"), "/a/x")
        XCTAssertEqual(PathText.normalize("~", currentFolder: "/"), NSHomeDirectory())
        XCTAssertEqual(PathText.normalize("$HOME/a", currentFolder: "/"), NSHomeDirectory() + "/a")
        XCTAssertEqual(PathText.normalize("pc", currentFolder: "/"), "PC")
        XCTAssertEqual(PathText.normalize("a", currentFolder: "PC"), "")
        XCTAssertEqual(PathText.normalize("file:///a%20b", currentFolder: "/"), "/a b")
        XCTAssertEqual(PathText.crumbs("/a/b").map(\.path), ["/", "/a", "/a/b"])
        XCTAssertEqual(PathText.crumbs("/Volumes/X/a").map(\.name), ["X", "a"])
        XCTAssertTrue(PathText.within("/a/b", "/a"))
        XCTAssertTrue(PathText.within("/a", "/"))
        XCTAssertFalse(PathText.within("/ab", "/a"))
        XCTAssertEqual(PathText.formatSize(1536), "1.5 KB")
        XCTAssertEqual(PathText.formatSize(2048), "2 KB")
    }

    func testCopyNames() {
        XCTAssertEqual(PathText.copyName("メモ.txt", isFolder: false) { _ in false }, "メモ_copy.txt")
        XCTAssertEqual(PathText.copyName("メモ.txt", isFolder: false) { $0 == "メモ_copy.txt" }, "メモ_copy2.txt")
        XCTAssertEqual(PathText.copyName("a.b", isFolder: true) { _ in false }, "a.b_copy")
        XCTAssertEqual(PathText.copyName(".gitignore", isFolder: false) { _ in false }, ".gitignore_copy")
    }

    func testQuery() {
        XCTAssertTrue(NameQuery("ロゴ PNG").matches("新ロゴ.png"))
        XCTAssertTrue(NameQuery("*.png").matches("a.PNG"))
        XCTAssertFalse(NameQuery("*.png").matches("a.png.txt"))
        XCTAssertTrue(NameQuery("a?c*").matches("abcd"))
        XCTAssertTrue(NameQuery(" ").isEmpty)
    }

    func testOrder() {
        let old = Entry(name: "b.txt", folder: "/", isFolder: false, modified: Date(timeIntervalSince1970: 1), size: 9)
        let new = Entry(name: "a10.txt", folder: "/", isFolder: false, modified: Date(timeIntervalSince1970: 2), size: 1)
        let small = Entry(name: "a9.txt", folder: "/", isFolder: false, modified: Date(timeIntervalSince1970: 0), size: 2)
        let inner = Entry(name: "z", folder: "/", isFolder: true, modified: Date(timeIntervalSince1970: 3))
        let all = [old, new, small, inner]
        func names(_ column: SortColumn, _ descending: Bool) -> [String] { all.sorted(by: EntryOrder(column: column, descending: descending).precedes).map(\.name) }
        XCTAssertEqual(names(.name, false), ["z", "a9.txt", "a10.txt", "b.txt"])
        XCTAssertEqual(names(.modified, true), ["a10.txt", "b.txt", "a9.txt", "z"])
        XCTAssertEqual(names(.modified, false), ["z", "a9.txt", "b.txt", "a10.txt"])
    }

    func testColors() {
        XCTAssertEqual(Palette.parse("＃ｆｆ８０００"), RGB(0xFF8000))
        XCTAssertEqual(Palette.parse("#abc"), RGB(0xAABBCC))
        XCTAssertNil(Palette.parse("#12345"))
        for value in [0x000000, 0xFFFFFF, 0x808080, 0x1E1E1E, 0xBFE9D8] {
            let color = RGB(value)
            let theme = Palette.theme(hue: 156, vividness: 1, exact: color, panel: color, box: color)
            for (text, back) in [(Shade.onSoda, Shade.soda), (.listInk, .panelBack), (.boxInk, .boxBack)] {
                XCTAssertGreaterThanOrEqual(Palette.contrast(theme.rgb(text), theme.rgb(back)), 4.5, "\(Palette.code(color)) \(text)")
            }
            let hsv = Palette.toHsv(color)
            XCTAssertEqual(Palette.fromHsv(hsv.hue, hsv.saturation, hsv.brightness), color)
        }
    }

    func testRead() throws {
        try write("a.txt", "1234")
        try write(".secret")
        try write(".DS_Store")
        try makeFolder("sub")
        try makeFolder("X.app")
        try FileManager.default.createSymbolicLink(atPath: path("link"), withDestinationPath: path("sub"))
        let shown = try Entry.read(folder, showHidden: false)
        XCTAssertEqual(Set(shown.map(\.name)), ["a.txt", "sub", "X.app", "link"])
        XCTAssertEqual(shown.first { $0.name == "a.txt" }?.size, 4)
        XCTAssertEqual(shown.first { $0.name == "X.app" }?.isFolder, false)
        let link = try XCTUnwrap(shown.first { $0.name == "link" })
        XCTAssertTrue(link.isFolder && !link.canDescend)
        XCTAssertNoThrow(try Entry.read(link.fullPath, showHidden: false))
        XCTAssertEqual(Set(try Entry.read(folder, showHidden: true).map(\.name)).subtracting(shown.map(\.name)), [".secret"])
        XCTAssertThrowsError(try Entry.read(path("none"), showHidden: false))
        XCTAssertTrue(try Entry.read("PC", showHidden: false).contains { $0.fullPath == "/" && $0.total > 0 })
    }

    func testTransfer() throws {
        let file = try write("a.txt", "new")
        try makeFolder("into")
        let old = try write("into/a.txt", "old")
        XCTAssertEqual(FileOps.conflicts([file], into: path("into")), [file])
        XCTAssertEqual(FileOps.transfer([file], into: path("into"), move: true).failures.count, 1)
        XCTAssertEqual(try String(contentsOfFile: old, encoding: .utf8), "old")
        XCTAssertEqual(FileOps.transfer([file], into: folder, move: false).made, [path("a_copy.txt")])
        XCTAssertEqual(FileOps.transfer([path("into")], into: path("into"), move: true).failures.count, 1)
        let moved = FileOps.transfer([path("a_copy.txt")], into: path("into"), move: true)
        XCTAssertEqual(moved.changes, [Change(from: path("a_copy.txt"), to: path("into/a_copy.txt"))])
        XCTAssertEqual(FileOps.restore(moved.changes).made, [path("a_copy.txt")])
        let thrown = FileOps.recycle([file])
        XCTAssertFalse(itemExists(file))
        XCTAssertTrue(thrown.changes[0].canRevert)
        XCTAssertEqual(FileOps.restore(thrown.changes).made, [file])
        XCTAssertTrue(itemExists(try FileOps.zip(["a.txt"], in: folder)))
    }

    func testSettings() throws {
        let other = path("other")
        try makeFolder("other")
        try SettingsStore.update {
            $0.bookmarks = ["/a", "/b"]
            $0.place = WindowPlace(x: 1, y: 2, width: 800, height: 600)
        }
        XCTAssertEqual(SettingsStore.load().bookmarks, ["/a", "/b"])
        XCTAssertEqual(SettingsStore.load().place?.width, 800)
        try SettingsStore.move(to: other, adopt: false)
        XCTAssertEqual(SettingsStore.folder, other)
        XCTAssertEqual(SettingsStore.load().bookmarks, ["/a", "/b"])
        XCTAssertEqual(SettingsStore.waiting(), [SettingsStore.home])
        ThumbnailCache.collect()
        XCTAssertEqual(SettingsStore.waiting(), [])
        try SettingsStore.move(to: SettingsStore.home, adopt: false)
        ThumbnailCache.collect()
        XCTAssertFalse(itemExists(SettingsStore.home + "/local.folder"))
        try "{broken".write(toFile: SettingsStore.home + "/local.settings", atomically: true, encoding: .utf8)
        XCTAssertEqual(SettingsStore.load(), Settings())
        XCTAssertTrue(itemExists(SettingsStore.home + "/local.settings.broken"))
    }

    func testIndex() async throws {
        try makeFolder("one/two")
        try write("one/two/deep.txt")
        try write("top.txt")
        let index = SearchIndex(root: folder, showHidden: false)
        defer { index.stop() }
        await until("読み終える") { index.complete }
        func find(_ text: String, _ limit: Int = 100) -> SearchHits {
            index.find(SearchRequest(folder: folder, query: NameQuery(text), fileExtension: nil, order: EntryOrder(column: .name, descending: false), limit: limit))
        }
        XCTAssertEqual(find("txt").rows.map(\.name), ["deep.txt", "top.txt"])
        XCTAssertEqual(find("txt", 1).rows.map(\.name), ["deep.txt"])
        XCTAssertEqual(find("txt", 1).total, 2)
        try write("one/two/added.txt")
        await until("変化に気付く") { index.isStale }
        index.update()
        XCTAssertEqual(find("added").total, 1)
    }

    // 窓を出して、移動、選択、検索、表示の切り替え、名前の変更までを通す
    func testBrowser() async throws {
        _ = NSApplication.shared
        try makeFolder("sub/inner")
        for number in 1...60 { try write("file\(number).txt") }
        let picture = NSImage(size: NSSize(width: 64, height: 64), flipped: false) { area in
            NSColor.systemPink.setFill()
            area.fill()
            return true
        }
        let bitmap = try XCTUnwrap(NSBitmapImageRep(data: try XCTUnwrap(picture.tiffRepresentation)))
        try XCTUnwrap(bitmap.representation(using: .png, properties: [:])).write(to: URL(fileURLWithPath: path("pink.png")))

        let browser = Browser(startFolder: folder)
        defer { browser.window.close() }
        await until("一覧が出る") { browser.list.rows.count == 62 }
        snapshot(browser, "details")
        XCTAssertTrue(NSScreen.screens.contains { $0.visibleFrame.contains(browser.window.frame) }, "窓が画面に収まる: \(browser.window.frame)")
        XCTAssertEqual(browser.list.frame.width, browser.list.enclosingScrollView?.frame.width)
        XCTAssertEqual(browser.list.rows.first?.name, "sub")

        browser.list.select([path("file3.txt")])
        browser.list.beginRename(try XCTUnwrap(browser.list.selected.first))
        XCTAssertTrue(browser.list.isRenaming)
        browser.window.makeFirstResponder(browser.list)
        XCTAssertFalse(browser.list.isRenaming)
        browser.rename(try XCTUnwrap(browser.list.selected.first), to: "renamed.txt")
        await until("名前が変わる") { browser.list.selection == [self.path("renamed.txt")] }
        browser.undo()
        await until("名前が戻る") { browser.list.selection == [self.path("file3.txt")] }

        browser.switchView(.compact)
        snapshot(browser, "compact")
        XCTAssertEqual(browser.list.enclosingScrollView?.frame.minY, 7, "見出しの場所を空けない")
        browser.switchView(.thumbnails)
        browser.list.select([path("pink.png")])
        browser.list.reveal(try XCTUnwrap(browser.list.rows.firstIndex { $0.name == "pink.png" }))
        snapshot(browser, "thumbnails-before")
        await until("絵ができる", 30) {
            browser.list.rows.first { $0.name == "pink.png" }.flatMap { Thumbnails.shared.picture($0, isWanted: { true }, done: {}, stale: {}) } != nil
        }
        await until("絵が保存される", 30) { ((try? FileManager.default.contentsOfDirectory(atPath: SettingsStore.folder + "/local.cache")) ?? []).contains { $0.hasSuffix(".heic") } }
        snapshot(browser, "thumbnails")
        browser.switchView(.details)

        browser.searchChanged("file1")
        XCTAssertEqual(browser.list.rows.count, 11)
        browser.searchChanged("inner")
        browser.setDeep(true)
        await until("下のフォルダから見つかる") { browser.list.rows.map(\.name) == ["inner"] }
        snapshot(browser, "deep")
        browser.setDeep(false)
        browser.searchChanged("")

        browser.open(path("sub"))
        await until("移る") { browser.current == self.path("sub") && browser.list.rows.count == 1 }
        browser.goBack()
        await until("戻る") { browser.current == self.folder && browser.list.selection == [self.path("sub")] }
        browser.newTab()
        await until("PC が出る") { browser.atComputer && !browser.list.rows.isEmpty }
        snapshot(browser, "pc")
        XCTAssertEqual(browser.tabs.count, 2)
        browser.close(browser.tab)
        XCTAssertEqual(browser.current, folder)
        browser.reopenTab()
        XCTAssertEqual(browser.tabs.count, 2)
        await until("PC を読み直す") { browser.atComputer && !browser.list.rows.isEmpty }

        browser.panelColor = RGB(0x1E1E1E)
        browser.boxColor = RGB(0x202040)
        browser.exactColor = RGB(0x303030)
        browser.showColors()
        snapshot(browser, "dark")
        browser.panel.prepare()
        snapshot(browser.panel.view, "settings")
    }

    // PONEXPLORER_SHOTS を決めておくと、見た目を画像で残す
    private func snapshot(_ browser: Browser, _ name: String) { snapshot(browser.root, name) }

    private func snapshot(_ view: NSView, _ name: String) {
        view.layoutSubtreeIfNeeded()
        guard let place = ProcessInfo.processInfo.environment["PONEXPLORER_SHOTS"], let bitmap = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: bitmap)
        try? FileManager.default.createDirectory(atPath: place, withIntermediateDirectories: true)
        try? bitmap.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: place + "/\(name).png"))
    }
}
