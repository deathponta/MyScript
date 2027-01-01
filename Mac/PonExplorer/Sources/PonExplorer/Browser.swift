import AppKit

// 1 つの窓。タブ、移動、検索、監視を受け持つ。ファイルの操作は Browser+Files.swift、窓の見た目は Browser+Window.swift
@MainActor
final class Browser: NSObject, NSWindowDelegate {
    static private(set) var all: [Browser] = []

    private static let shownLimit = 5000
    private static let closedLimit = 20
    private static let touchedLimit = 100 // これより多ければ、1 個ずつ調べるより一覧を読み直すほうが軽い

    // ---- 画面の部品 ----
    let window: BrowserWindow
    private(set) lazy var list = FileListView(self)
    private(set) lazy var header = ListHeader(list)
    private(set) lazy var tabBar = TabBar(self)
    private(set) lazy var address = AddressBar(self)
    private(set) lazy var search = SearchBar(self)
    private(set) lazy var sidebar = Sidebar(self)
    private(set) lazy var root = RootView(self)
    private(set) lazy var panel = SettingsPanel(self)
    let dropFrame = DropFrame()

    // ---- タブ ----
    private(set) var tabs: [Tab] = []
    private(set) var tab = Tab("")
    private var closedTabs: [(tab: Tab, index: Int)] = []

    // ---- 一覧 ----
    private(set) var entries: [Entry] = []
    private(set) var order = EntryOrder(column: .name, descending: false)
    private(set) var choices: [FilterChoice] = [FilterChoice(fileExtension: nil, count: 0)]
    private(set) var showHidden = false
    private var moves = 0 // 移動を始めるたびに増える。待っている間に別の移動が始まったかを見分ける
    private var loadId = 0
    private var moving: Int? // 移動のための読み込み。終わったら nil
    var leavingAddress: Task<Void, Never>? // アドレスバーに打った行き先へ移っている途中

    // ---- 検索 ----
    private(set) var deep = false
    private(set) var hits: SearchHits? // サブフォルダも探した結果を出している時だけある
    private var query = NameQuery("")
    private var searchDone = false
    private var searchId = 0
    private var restoring: (select: Set<String>, offset: CGFloat?)? // 結果が出たら戻す選択とスクロール位置
    private lazy var searchTimer = QuietTimer { [weak self] in self?.autoSearch() }

    // ---- 監視 ----
    private var watcher: FolderWatcher?
    private var contentWatcher: TreeWatcher?
    private var touched: [String: Date] = [:]
    private var touchedWaiting = false
    private var staleWhileMinimized = false
    private var carrying = false // アドレスバーのフォルダを運んでいる間は見張らない
    private lazy var reloadTimer = QuietTimer { [weak self] in self?.autoReload() }

    // ---- 色と設定 ----
    var hue = Palette.defaultHue
    var vividness = 1.0
    var exactColor: RGB?
    var panelColor: RGB?
    var boxColor: RGB?
    var colorChanged = false
    private(set) var theme = Palette.theme(hue: Palette.defaultHue, vividness: 1, exact: nil, panel: nil, box: nil)
    private(set) var bookmarks: [String] = []
    private var settingsSeen = Date.distantPast
    private var storageLost: String? // 保存先が見つからない間、他に案内が無ければ出しておく

    // ---- 窓 ----
    private(set) var message: String?
    var busyText: String? { didSet { showStatus() } }
    var deleting = false // 削除の間は、同じ物をもう一度送らない
    var dragCache: DragContents?
    var normalFrame = NSRect.zero // 最大化していない時の位置
    private var activatedAt = Date.distantPast
    private var closed = false

    var current: String { tab.folder }
    var atComputer: Bool { current == PathText.computer }
    var isDeep: Bool { !query.isEmpty && deep && !atComputer } // 全部のドライブを読ませない
    var activeFor: TimeInterval { Date().timeIntervalSince(activatedAt) }

    // torn は、別の窓から引き出されたタブ。渡された時は前回のタブを復元しない
    init(startFolder: String? = nil, torn: Tab? = nil, from source: Browser? = nil, at screen: NSPoint? = nil) {
        window = BrowserWindow(contentRect: NSRect(x: 0, y: 0, width: 1100, height: 700),
                               styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        super.init()
        Browser.all.append(self)
        window.browser = self
        window.isReleasedWhenClosed = false
        window.tabbingMode = .disallowed // macOS の標準のタブとは別物
        window.minSize = NSSize(width: 720, height: 400)
        window.contentView = root

        let settings = SettingsStore.load()
        settingsSeen = SettingsStore.stamp
        checkStorage()
        sidebar.width = source?.sidebar.width ?? CGFloat(settings.sidebarWidth)
        sidebar.setClosed(recent: settings.recentClosed, drives: settings.drivesClosed)
        showHidden = settings.showHidden
        bookmarks = settings.bookmarks
        takeColors(settings)
        if let source {
            order = source.order
            deep = source.deep
        }
        search.show(deep: deep)
        showView(source?.list.mode ?? (settings.thumbnails ? .thumbnails : settings.compact ? .compact : .details))
        RecentFolders.take(settings.recent)
        place(settings, like: source, at: screen)
        window.delegate = self

        NotificationCenter.default.addObserver(self, selector: #selector(recentChanged), name: RecentFolders.changed, object: nil)
        for name in [NSWorkspace.didMountNotification, NSWorkspace.didUnmountNotification, NSWorkspace.didRenameVolumeNotification] {
            NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(drivesChanged), name: name, object: nil)
        }

        if let torn {
            tabs = [torn]
            show(torn)
        } else {
            restoreTabs(startFolder, settings)
        }
        sidebar.showAll()
        showDrives()
        window.makeKeyAndOrderFront(nil)
        window.makeFirstResponder(list)
    }

    func start(_ work: @escaping @MainActor () async -> Void) { Task { await work() } }

    // ---- 移動 ----

    private func newLoad() -> Int {
        loadId += 1
        return loadId
    }

    @discardableResult
    func navigate(_ folder: String, record: Bool = true, select: String? = nil) async -> Bool {
        moves += 1
        let mine = newLoad()
        moving = mine
        let loaded = await load(folder, mine)
        if moving == mine { moving = nil }
        guard let loaded else { return false }

        // 履歴の行き来や今のフォルダの読み直しでは切り替えない。通常の開きだけ既存タブへ切り替える
        if record, !samePath(current, folder), let existing = tabs.first(where: { $0 !== tab && samePath($0.folder, folder) }) {
            existing.entries = loaded
            if let select { existing.selection = [select] }
            show(existing)
            RecentFolders.visit(folder)
            return true
        }
        if !samePath(current, folder) {
            tab.fileExtension = nil
            if tab.index?.covers(folder) != true { tab.dropIndex() } // 検索の文字は残し、移った先でも同じ文字で探す
            if record {
                tab.back.append(current)
                tab.forward.removeAll()
            }
        }
        tab.folder = folder
        showLocation()
        showEntries(loaded, select.map { [$0] } ?? [], select == nil ? 0 : nil)
        RecentFolders.visit(folder)
        return true
    }

    func open(_ folder: String) { start { await self.navigate(folder) } }

    private func showLocation() {
        window.title = "\(PathText.name(current)) - PonExplorer"
        address.showFolder()
        query = NameQuery(tab.search)
        search.show(text: tab.search)
        watch(current)
        sidebar.showCurrent()
        root.showButtons()
        tabBar.needsDisplay = true
    }

    // 後から始めた読み込みに追い越された時と、失敗した時は nil
    private func load(_ folder: String, _ mine: Int) async -> [Entry]? {
        root.status = "読み込み中"
        while true {
            let hidden = showHidden
            let result = await offMain { Result { try Entry.read(folder, showHidden: hidden) } }
            if mine != loadId || closed { return nil }
            if hidden != showHidden { continue } // 読んでいる間に設定が変わった
            switch result {
            case .success(let found):
                showMessage(nil)
                return found
            case .failure(let error):
                let code = (error as NSError).code
                if code == NSFileReadNoPermissionError {
                    showMessage("開く権限がない: \(folder)\nシステム設定の「プライバシーとセキュリティ」で、PonExplorer に許可が要ることがある。")
                } else if code == NSFileReadNoSuchFileError || code == NSFileNoSuchFileError {
                    showMessage("フォルダが見つからない: \(folder)")
                } else {
                    showMessage("開けない: \(folder)\n\(error.localizedDescription)")
                }
                showStatus()
                return nil
            }
        }
    }

    func reload() async {
        // 移動中に今のフォルダを読み直すと、移動のほうが取り消される
        if current.isEmpty || moving != nil { return }
        let folder = current
        guard let loaded = await load(folder, newLoad()), samePath(folder, current) else { return }
        let kept = keptPlace()
        showEntries(loaded, kept.select, kept.offset)
    }

    // 検索の控えも捨てて、今のディスクの中身を映す
    func refresh() {
        tab.dropIndex()
        start { await self.reload() }
    }

    // 読み直して、pick の返した物を選ぶ。サブフォルダの検索結果は、変化のあったフォルダだけが自動で読み直される
    func readAndSelect(_ paths: [String]) async {
        let folder = current
        // 同時に始まった自動更新に追い越されることがある
        for _ in 0..<3 {
            if moving != nil || isDeep || !samePath(folder, current) { return }
            guard let loaded = await load(folder, newLoad()) else { continue }
            if samePath(folder, current) { showEntries(loaded, Set(paths), nil) }
            return
        }
    }

    // 戻る・進む・上へ・星は、アドレスバーに打った行き先へ移り終えてから効かせる
    func goBack() {
        start {
            await self.leavingAddress?.value
            guard let last = self.tab.back.last else { return }
            let from = self.current, here = self.tab
            guard await self.navigate(last, record: false, select: from) else { return }
            here.back.removeLast()
            here.forward.append(from)
            self.root.showButtons()
        }
    }

    func goForward() {
        start {
            await self.leavingAddress?.value
            guard let next = self.tab.forward.last else { return }
            let from = self.current, here = self.tab
            guard await self.navigate(next, record: false) else { return }
            here.forward.removeLast()
            here.back.append(from)
            self.root.showButtons()
        }
    }

    func goUp() {
        start {
            await self.leavingAddress?.value
            if !self.atComputer { await self.navigate(PathText.parent(self.current) ?? PathText.computer, select: self.current) }
        }
    }

    // アドレスバーで Enter を押した時
    func go(to text: String) {
        let path = PathText.normalize(text, currentFolder: current)
        if path.isEmpty { return showMessage("パスとして読めない: \(text)") }
        start {
            if await offMain({ itemExists(path) && !directoryExists(path) }) {
                self.address.endEdit()
                self.openFile(path)
            } else if await self.navigate(path) { self.window.makeFirstResponder(self.list) }
        }
    }

    // Enter を押さずに欄を離れた時。ファイルは起動せず、入っているフォルダで選ぶだけにする
    func openTyped(_ text: String) {
        let path = PathText.normalize(text, currentFolder: current)
        if path.isEmpty || samePath(path, current) { return }
        moves += 1
        let mine = moves
        leavingAddress = Task {
            let isFile = await offMain { itemExists(path) && !directoryExists(path) }
            if mine != self.moves { return } // 離れるついでに押した行き先を優先する
            if isFile { await self.navigate(PathText.parent(path) ?? "/", select: path) } else { await self.navigate(path) }
        }
    }

    // ---- 一覧とフィルタ ----

    // offset が nil なら、選んだ行が見える所まで送る
    private func showEntries(_ next: [Entry], _ select: Set<String>, _ offset: CGFloat?) {
        entries = next
        tab.entries = next
        if isDeep {
            restoring = (select, offset)
            searchDeep(update: true)
            return
        }
        stopSearch()
        showFolder(select, offset)
    }

    private func showFolder(_ select: Set<String>, _ offset: CGFloat?) {
        hits = nil
        showChoices([FilterChoice(fileExtension: nil, count: entries.count)] + FilterChoice.counted(entries))
        showColumns()
        let wanted = tab.fileExtension
        let rows = entries.filter { (wanted == nil || !$0.isFolder && $0.fileExtension == wanted) && query.matches($0.name) }
        list.show(rows.sorted(by: order.precedes), select: select, offset: offset)
        showEmpty()
    }

    private func showChoices(_ next: [FilterChoice]) {
        if !next.contains(where: { $0.fileExtension == tab.fileExtension }) { tab.fileExtension = nil }
        if next != choices { choices = next }
        tabBar.showChoices()
    }

    func pickFilter(_ fileExtension: String?) {
        tab.fileExtension = fileExtension
        applySearch()
    }

    private func showColumns() {
        list.setColumns(atComputer ? [.name, .type, .space] : hits != nil ? [.name, .location, .modified, .type, .size] : [.name, .modified, .type, .size])
        header.needsDisplay = true
    }

    private func showEmpty() {
        let searching = hits != nil && !searchDone
        // 検索の文字は移っても残るので、空のフォルダと取り違えないようにする
        root.emptyText = !list.rows.isEmpty || searching ? nil : hits == nil && entries.isEmpty ? "空のフォルダ"
            : query.isEmpty ? "見つからない" : "「\(tab.search.trimmingCharacters(in: .whitespaces))」は見つからない"
        showStatus()
    }

    func selectionChanged() { showStatus() }

    private func showStatus() {
        if let busyText {
            root.status = busyText
            return
        }
        var text: String
        if let hits {
            text = searchDone ? "\(hits.total.formatted()) 件見つかった(\(hits.scanned.formatted()) 件の中から)"
                : "検索中　\(hits.total.formatted()) 件(\(hits.scanned.formatted()) 件まで確認)"
            if hits.total > hits.rows.count { text += "　先頭の \(hits.rows.count.formatted()) 件を表示" }
        } else if tab.fileExtension == nil && query.isEmpty {
            text = "\(list.rows.count) 項目"
        } else {
            text = "\(list.rows.count) 項目を表示(全 \(entries.count) 項目)"
        }
        let selected = list.selected
        if !selected.isEmpty {
            text += "　\(selected.count) 個を選択"
            if selected.allSatisfy({ !$0.isFolder && !$0.isPackage }) { text += "　\(PathText.formatSize(selected.reduce(0) { $0 + $1.size }))" }
        }
        root.status = text
    }

    func showMessage(_ text: String?) {
        message = text ?? storageLost
        root.showMessage()
    }

    func sort(by column: SortColumn) {
        order = EntryOrder(column: column, descending: column == order.column ? !order.descending : column == .modified) // 更新日時は新しい順から始める
        header.needsDisplay = true
        if hits != nil { searchDeep(update: false) } // 先頭の件数しか出していないので、全部から選び直す
        else { list.show(list.rows.sorted(by: order.precedes), select: list.selection, offset: list.offset) }
    }

    // ---- 表示の切り替え ----

    private func showView(_ next: ViewMode) {
        list.setMode(next) {
            header.isHidden = next != .details
            root.showButtons()
            root.relayoutMain()
        }
    }

    func switchView(_ next: ViewMode) {
        if next == list.mode { return }
        showView(next)
        for other in tabs { other.offset = 0 } // 縦の画素数と横の画素数は意味が違うので持ち越せない
        if !current.isEmpty { watch(current) } // 見張る変化の種類が変わる
        if next == .thumbnails { start { await self.reload() } } // 他の表示の間に中身の変わったファイルを、古い絵のまま出さない
    }

    // 奥へ回すと大きく、手前へ回すと小さくなる
    func turnView(_ steps: Int) {
        switchView(ViewMode(rawValue: min(max(list.mode.rawValue - steps, 0), ViewMode.compact.rawValue)) ?? .details)
    }

    // ---- 検索 ----

    private func keptPlace() -> (select: Set<String>, offset: CGFloat?) { restoring ?? (list.selection, list.offset) }

    func searchChanged(_ text: String) {
        tab.search = text
        applySearch()
    }

    func setDeep(_ next: Bool) {
        deep = next
        if !next {
            searchId += 1
            for other in tabs { other.dropIndex() }
        }
        applySearch()
    }

    private func applySearch() {
        query = NameQuery(tab.search)
        if isDeep {
            restoring = (keptPlace().select, 0)
            searchDeep(update: false)
        } else {
            let select = keptPlace().select
            stopSearch()
            showFolder(select, 0)
        }
    }

    // 途中まで読んだ控えは捨てる。残すと、見ていない間もディスクを読み続ける
    private func stopSearch() {
        searchId += 1
        searchTimer.stop()
        restoring = nil
        if let index = tab.index, !index.complete { tab.dropIndex() }
    }

    // update は、変化のあったフォルダを読み直してから探す
    private func searchDeep(update: Bool) {
        searchId += 1
        let mine = searchId
        let index = tab.index ?? SearchIndex(root: current, showHidden: showHidden)
        tab.index = index
        index.changed = { [weak self, weak index] in
            guard let self, self.tab.index === index, self.isDeep, !self.staleWhileMinimized else { return }
            self.searchTimer.schedule()
        }
        let request = SearchRequest(folder: current, query: query, fileExtension: tab.fileExtension, order: order, limit: Browser.shownLimit)
        start {
            if update { await offMain { index.update() } }
            while mine == self.searchId && !self.closed {
                let done = index.complete
                let started = Date()
                let found = await offMain { index.find(request) }
                if mine != self.searchId || self.closed { return }
                self.showHits(found, done)
                if done {
                    if index.isStale { self.searchTimer.schedule() } // 読んでいる間に変化があった
                    return
                }
                // 読み終わるまで途中経過を出す。探し直しが重くなるほど間隔を空ける
                let pause = max(0.2, Date().timeIntervalSince(started) * 5)
                await offMain { index.waitForWalk(pause) }
            }
        }
    }

    private func autoSearch() {
        if window.isMiniaturized { staleWhileMinimized = true } else if isDeep { searchDeep(update: true) }
    }

    private func showHits(_ found: SearchHits, _ done: Bool) {
        let same = hits.map { $0.rows.count == found.rows.count && zip($0.rows, found.rows).allSatisfy { $0 === $1 } } ?? false
        let kept = keptPlace()
        hits = found
        searchDone = done
        var next = [FilterChoice(fileExtension: nil, count: found.found)] + found.extensions
        if let chosen = tab.fileExtension, !next.contains(where: { $0.fileExtension == chosen }) { next.append(FilterChoice(fileExtension: chosen, count: 0)) }
        showChoices(next)
        showColumns()
        if !same { list.show(found.rows, select: kept.select, offset: kept.offset) }
        showEmpty()
        if done || !found.rows.isEmpty { restoring = nil }
    }

    // ---- 監視 ----

    private func stopWatching() {
        watcher = nil
        contentWatcher?.stop()
        contentWatcher = nil
        reloadTimer.stop()
    }

    private func watch(_ folder: String) {
        stopWatching()
        touched.removeAll()
        staleWhileMinimized = false
        if carrying || atComputer || closed { return }
        watcher = FolderWatcher(folder) { [weak self] in self?.scheduleReload() }
        // 中身の変化は、絵を出している時だけ追う
        guard list.mode == .thumbnails else { return }
        contentWatcher = TreeWatcher(folder) { [weak self] events, _ in
            for event in events where event.changesContent && PathText.isIn(event.path, folder) { self?.noteChange(event.path) }
        }
    }

    private func scheduleReload() {
        if !staleWhileMinimized { reloadTimer.schedule() }
    }

    private func autoReload() {
        if window.isMiniaturized { staleWhileMinimized = true } else { start { await self.reload() } }
    }

    // 中身の変わったファイル。書き込みが止まってから、サイズと日時を取り直す
    func noteChange(_ path: String) {
        touched[path] = Date()
        waitForSettled()
    }

    private func waitForSettled() {
        if touchedWaiting || touched.isEmpty { return }
        touchedWaiting = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.25) { [weak self] in self?.takeSettled() }
    }

    private func takeSettled() {
        touchedWaiting = false
        if window.isMiniaturized {
            touched.removeAll()
            staleWhileMinimized = true
            return
        }
        let settled = Set(touched.filter { Date().timeIntervalSince($0.value) >= 0.5 }.keys)
        for path in settled { touched.removeValue(forKey: path) }
        waitForSettled()
        if settled.isEmpty { return }
        if settled.count > Browser.touchedLimit { return scheduleReload() }
        let rows = list.rows.filter { !$0.isFolder && settled.contains($0.fullPath) }
        start {
            let paths = rows.map(\.fullPath)
            let stamps = await offMain { paths.map(Entry.stampOf) }
            for (row, stamp) in zip(rows, stamps) { if let stamp { row.update(stamp) } }
            self.list.needsDisplay = true
        }
    }

    // ---- アドレスバーのフォルダを運ぶ ----

    func beginCarry() {
        stopWatching()
        carrying = true
    }

    // 運んだフォルダの中を開いているので、動いたら付いていく。この窓の中で動かした分は transfer が直す
    func endCarry(_ folder: String) {
        carrying = false
        endDrop()
        start {
            try? await Task.sleep(nanoseconds: 500_000_000) // Finder は、離した後で動かし始める
            if self.closed || self.carrying || !PathText.within(self.current, folder) { return }
            let left = await offMain { () -> String? in
                var at: String? = folder
                while let path = at, !directoryExists(path) { at = PathText.parent(path) }
                return at
            }
            if let left, !samePath(left, folder) { await self.navigate(left) } else {
                self.watch(self.current)
                await self.reload()
            }
        }
    }

    // from が to へ動いた。その中を開いているタブの行き先を直す
    static func follow(_ changes: [Change]) async {
        for browser in all {
            var moved = false
            for change in changes {
                for tab in browser.tabs where PathText.within(tab.folder, change.from) {
                    tab.folder = change.to + tab.folder.dropFirst(change.from.count)
                    tab.dropIndex()
                    if tab === browser.tab { moved = true } else { tab.entries = nil }
                }
            }
            browser.tabBar.needsDisplay = true
            if !moved { continue }
            browser.showLocation()
            await browser.reload()
        }
    }

    // ---- タブ ----

    private func restoreTabs(_ requested: String?, _ settings: Settings) {
        tabs = settings.tabs.filter { !$0.isEmpty }.map(Tab.init)
        var active = tabs.indices.contains(settings.activeTab) ? tabs[settings.activeTab] : tabs.first
        if let requested {
            let asked = PathText.normalize(requested, currentFolder: FileManager.default.currentDirectoryPath)
            if !asked.isEmpty {
                active = tabs.first { samePath($0.folder, asked) } ?? Tab(asked)
                if let active, !tabs.contains(where: { $0 === active }) { tabs.append(active) }
            }
        }
        let first = active ?? Tab(PathText.computer)
        if tabs.isEmpty { tabs = [first] }
        show(first)
    }

    // 読むのも監視するのも表に出ているタブだけ。裏のタブはディスクに触らない
    func show(_ next: Tab) {
        if next === tab { return }
        rememberPlace()
        stopSearch()
        loadId += 1
        moves += 1
        moving = nil

        tab = next
        showMessage(nil)
        showLocation()
        let cached = tab.entries
        showEntries(cached ?? [], tab.selection, tab.offset)
        if cached == nil {
            tab.entries = nil
            // 読み終わるまで、選択と位置は空の一覧に消されないよう控えておく
            restoring = (next.selection, next.offset)
            root.emptyText = nil
        }
        window.makeFirstResponder(list)
        start {
            await self.reload()
            // 初めて読んだ時だけ数える。開いてあるタブの行き来では並べ替えない
            if cached == nil && self.tab === next && next.entries != nil { RecentFolders.visit(next.folder) }
        }
    }

    private func rememberPlace() {
        let kept = keptPlace()
        tab.selection = kept.select
        tab.offset = kept.offset ?? 0
    }

    @discardableResult
    func openTab(_ folder: String, show shown: Bool, at index: Int? = nil) -> Tab {
        // 同じフォルダのタブがあれば、新しいタブは作らず既存をアクティブにする
        if let existing = tabs.first(where: { samePath($0.folder, folder) }) {
            show(existing)
            return existing
        }
        let added = Tab(folder)
        tabs.insert(added, at: min(index ?? position(tab) + 1, tabs.count))
        tabBar.needsDisplay = true
        if shown { show(added) }
        return added
    }

    func position(_ target: Tab) -> Int { tabs.firstIndex { $0 === target } ?? tabs.count - 1 }

    func newTab() { openTab(PathText.computer, show: true, at: tabs.count) }

    func duplicate(_ source: Tab) {
        let copy = Tab(source.folder)
        copy.back = source.back
        copy.forward = source.forward
        tabs.insert(copy, at: position(source) + 1)
        show(copy)
    }

    func close(_ target: Tab) {
        guard let index = tabs.firstIndex(where: { $0 === target }) else { return }
        if tabs.count == 1 { return window.close() }
        remove(target)
        target.entries = nil
        target.fileExtension = nil
        target.dropIndex()
        closedTabs.append((target, index))
        if closedTabs.count > Browser.closedLimit { closedTabs.removeFirst() }
    }

    func closeOthers(_ keep: Tab) {
        show(keep)
        for other in tabs where other !== keep { close(other) }
    }

    // 最後の 1 枚には使わない
    private func remove(_ target: Tab) {
        let index = position(target)
        if target === tab { show(tabs[index + 1 < tabs.count ? index + 1 : index - 1]) }
        tabs.removeAll { $0 === target }
        tabBar.needsDisplay = true
    }

    func reopenTab() {
        guard let last = closedTabs.popLast() else { return }
        tabs.insert(last.tab, at: min(last.index, tabs.count))
        show(last.tab)
    }

    func stepTab(_ step: Int) { show(tabs[(position(tab) + step + tabs.count) % tabs.count]) }
    func pickTab(_ index: Int) { if tabs.indices.contains(index) { show(tabs[index]) } }

    func moveTab(_ target: Tab, to index: Int) {
        let from = position(target)
        if from == index || !tabs.indices.contains(index) { return }
        tabs.insert(tabs.remove(at: from), at: index)
        tabBar.needsDisplay = true
    }

    // 履歴、フィルタ、選択、スクロール位置はタブが持っているので、そのまま新しい窓へ移る
    func tearOff(_ target: Tab, at screen: NSPoint) {
        if target === tab { rememberPlace() }
        remove(target)
        _ = Browser(torn: target, from: self, at: screen)
    }

    func dock(_ target: Tab, into other: Browser, at index: Int) {
        if target === tab { rememberPlace() }
        if tabs.count > 1 { remove(target) } else {
            stopSearch()
            tabs.removeAll()
            tab = Tab("")
            window.close()
        }
        target.dropIndex()
        other.tabs.insert(target, at: min(index, other.tabs.count))
        other.show(target)
        other.window.makeKeyAndOrderFront(nil)
    }

    func openWindow(_ folder: String) {
        _ = Browser(torn: Tab(folder), from: self, at: NSPoint(x: window.frame.minX + 130, y: window.frame.maxY - 60))
    }

    // ---- 設定 ----

    func setShowHidden(_ next: Bool) {
        takeHidden(next)
        updateSettings { $0.showHidden = next }
    }

    private func takeHidden(_ next: Bool) {
        if next == showHidden { return }
        showHidden = next
        for open in tabs { open.dropIndex() } // 隠しファイルの有無が違う控えは使えない
        start { await self.reload() }
    }

    @discardableResult
    func updateSettings(_ change: (inout Settings) -> Void) -> Settings? {
        do {
            let settings = try SettingsStore.update(change)
            settingsSeen = SettingsStore.stamp
            return settings
        } catch {
            showMessage("設定を保存できない: \(error.localizedDescription)")
            return nil
        }
    }

    func changeBookmarks(_ change: (inout [String]) -> Void) {
        guard let settings = updateSettings({ change(&$0.bookmarks) }) else { return }
        bookmarks = settings.bookmarks
        sidebar.showAll()
    }

    var isMarked: Bool { bookmarks.contains { samePath($0, current) } }

    func addBookmarks(_ folders: [String], at index: Int) {
        changeBookmarks { list in
            var at = min(index, list.count)
            for folder in folders where !list.contains(where: { samePath($0, folder) }) {
                list.insert(folder, at: at)
                at += 1
            }
        }
    }

    func removeBookmark(_ folder: String) { changeBookmarks { $0.removeAll { samePath($0, folder) } } }

    func moveBookmark(_ folder: String, to index: Int) {
        changeBookmarks { list in
            guard let from = list.firstIndex(where: { samePath($0, folder) }), index != from, index != from + 1 else { return }
            list.insert(list.remove(at: from), at: min(from < index ? index - 1 : index, list.count - 1))
        }
    }

    func toggleStar() {
        start {
            await self.leavingAddress?.value
            if self.isMarked { self.removeBookmark(self.current) } else { self.addBookmarks([self.current], at: self.bookmarks.count) }
        }
    }

    private func takeColors(_ saved: Settings) {
        hue = min(max(saved.hue, 0), 360)
        vividness = min(max(saved.vividness, 0), Palette.maxVividness)
        exactColor = Palette.parse(saved.color)
        panelColor = Palette.parse(saved.panelColor)
        boxColor = Palette.parse(saved.boxColor)
        showColors()
    }

    func showColors() {
        theme = Palette.theme(hue: hue, vividness: vividness, exact: exactColor, panel: panelColor, box: boxColor)
        // タイトルバー。無ければ macOS の標準の色
        window.titlebarAppearsTransparent = boxColor != nil
        window.backgroundColor = boxColor?.color ?? .windowBackgroundColor
        window.appearance = NSAppearance(named: boxColor.map(Palette.wantsDarkTitle) == true ? .darkAqua : .aqua)
        root.paint()
    }

    // 色を動かしている間は書かず、パネルを閉じた時に 1 回だけ保存する
    func saveColors() {
        if !colorChanged { return }
        colorChanged = false
        updateSettings {
            $0.hue = hue
            $0.vividness = vividness
            $0.color = exactColor.map(Palette.code)
            $0.panelColor = panelColor.map(Palette.code)
            $0.boxColor = boxColor.map(Palette.code)
        }
    }

    private func checkStorage() {
        let before = storageLost
        storageLost = SettingsStore.isMissing
            ? "設定の保存先が見つからない: \(SettingsStore.folder)\nつないで起動し直すか、歯車の「フォルダを選ぶ」で選び直す。それまで設定は保存されない。" : nil
        if storageLost != before && (message == nil || message == before) { showMessage(nil) }
    }

    func moveStorage(to next: String, adopt: Bool) {
        do { try SettingsStore.move(to: next, adopt: adopt) }
        catch { return showMessage("保存先を変えられない: \(next)\n\(error.localizedDescription)") }
        takeSettings()
        DispatchQueue.global(qos: .utility).async { ThumbnailCache.collect() }
        showMessage("設定とキャッシュの保存先を変えた: \(SettingsStore.folder)")
    }

    private func takeSettings() {
        let saved = SettingsStore.load()
        settingsSeen = SettingsStore.stamp
        checkStorage()
        if SettingsStore.isMissing { return } // 読めなかっただけなので、今の見た目を保つ
        bookmarks = saved.bookmarks
        RecentFolders.take(saved.recent)
        if !colorChanged { takeColors(saved) }
        takeHidden(saved.showHidden)
        sidebar.showAll()
    }

    // ---- 窓の知らせ ----

    @objc private func recentChanged() { sidebar.recentChanged() }

    @objc private func drivesChanged() {
        showDrives()
        if atComputer { scheduleReload() }
    }

    private func showDrives() {
        start {
            let drives = await offMain { (try? Entry.read(PathText.computer, showHidden: false)) ?? [] }
            self.sidebar.drives = drives.compactMap { entry in entry.drive.map { Place(name: entry.name, path: $0) } }
            self.sidebar.showAll()
        }
    }

    // 別の窓で変えたブックマークと設定を取り込む
    func windowDidBecomeKey(_ notification: Notification) {
        activatedAt = Date()
        list.needsDisplay = true // 切り取りの印は、他のソフトでコピーすると消える
        if SettingsStore.stamp != settingsSeen { takeSettings() }
    }

    func windowDidResignKey(_ notification: Notification) { list.needsDisplay = true }

    func windowDidDeminiaturize(_ notification: Notification) {
        if !staleWhileMinimized { return }
        staleWhileMinimized = false
        start { await self.reload() }
    }

    func windowDidMove(_ notification: Notification) { rememberFrame() }
    func windowDidResize(_ notification: Notification) { rememberFrame() }

    private func rememberFrame() {
        if !window.isZoomed && !window.isMiniaturized && !window.styleMask.contains(.fullScreen) { normalFrame = window.frame }
    }

    func save() {
        saveColors()
        updateSettings {
            $0.sidebarWidth = Double(sidebar.width)
            $0.width = Double(normalFrame.width)
            $0.height = Double(normalFrame.height)
            $0.place = WindowPlace(x: Int(normalFrame.minX), y: Int(normalFrame.minY), width: Int(normalFrame.width), height: Int(normalFrame.height))
            $0.maximized = window.isZoomed
            $0.thumbnails = list.mode == .thumbnails
            $0.compact = list.mode == .compact
            $0.drivesClosed = sidebar.drivesClosed
            $0.recentClosed = sidebar.recentClosed
            $0.recent = RecentFolders.merge($0.recent)
            if !tabs.isEmpty {
                $0.tabs = tabs.map(\.folder)
                $0.activeTab = position(tab)
            }
        }
    }

    func windowWillClose(_ notification: Notification) {
        if closed { return }
        save()
        closed = true
        loadId += 1
        searchId += 1
        stopWatching()
        list.stopRenameTimer()
        for open in tabs { open.dropIndex() }
        NotificationCenter.default.removeObserver(self)
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        // 窓の部品がまだ知らせを処理している途中なので、手放すのは後にする
        DispatchQueue.main.async { Browser.all.removeAll { $0 === self } }
    }
}
