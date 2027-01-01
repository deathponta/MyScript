import AppKit

// ドラッグしている物。ディスクを見るのは 1 回のドラッグにつき 1 度だけ
struct DragContents {
    static let bookmarkType = NSPasteboard.PasteboardType("local.ponexplorer.bookmark")
    static let types: [NSPasteboard.PasteboardType] = [.fileURL, bookmarkType]
        + NSFilePromiseReceiver.readableDraggedTypes.map { NSPasteboard.PasteboardType($0) }

    let number: Int
    let paths: [String]
    let bookmark: String?
    let promises: [NSFilePromiseReceiver] // 落とした後でファイルを作るソフトから
    let onlyFiles: Bool
    var volumes: [String: Bool] = [:] // 落とす先ごとの、全部が同じドライブにあるか

    init(_ info: NSDraggingInfo) {
        let board = info.draggingPasteboard
        number = info.draggingSequenceNumber
        paths = Clipboard.files(board)
        bookmark = board.string(forType: DragContents.bookmarkType)
        promises = paths.isEmpty ? board.readObjects(forClasses: [NSFilePromiseReceiver.self], options: nil) as? [NSFilePromiseReceiver] ?? [] : []
        onlyFiles = bookmark == nil && !paths.contains { directoryExists($0) && !NSWorkspace.shared.isFilePackage(atPath: $0) }
    }

    var folders: [String] { bookmark.map { [$0] } ?? paths.filter { directoryExists($0) && !NSWorkspace.shared.isFilePackage(atPath: $0) } }
}

extension Browser {
    // ---- 開く ----

    func openClicked(_ entry: Entry, showInfo: Bool) { showInfo ? self.showInfo([entry.fullPath]) : open(entry) }

    func open(_ entry: Entry) { entry.isFolder ? open(entry.fullPath) : openFile(entry.fullPath) }

    func openSelected() { openItems(list.selected) }

    private func openItems(_ items: [Entry]) {
        if items.count == 1 { return open(items[0]) }
        for file in items where !file.isFolder { openFile(file.fullPath) }
    }

    func openFile(_ path: String) {
        let url = URL(fileURLWithPath: path)
        start {
            // フォルダへのエイリアスを既定の動作に任せると、Finder が開く
            let folder = await offMain { () -> String? in
                guard (try? url.resourceValues(forKeys: [.isAliasFileKey]))?.isAliasFile == true,
                      let target = try? URL(resolvingAliasFileAt: url, options: [.withoutUI, .withoutMounting]),
                      directoryExists(target.path), !NSWorkspace.shared.isFilePackage(atPath: target.path) else { return nil }
                return target.path
            }
            if let folder { await self.navigate(folder) }
            else if !NSWorkspace.shared.open(url) { self.showMessage("開けない: \(path)") }
        }
    }

    // Finder の「情報を見る」
    private func showInfo(_ paths: [String]) {
        let board = NSPasteboard.withUniqueName()
        board.clearContents()
        board.setPropertyList(paths, forType: NSPasteboard.PasteboardType("NSFilenamesPboardType"))
        if !NSPerformService("Finder/Show Info", board) { showMessage("情報を見る画面を開けない: \(PathText.name(paths[0]))") }
    }

    func openLocation(_ entry: Entry) { start { await self.navigate(entry.folder, select: entry.fullPath) } }

    // ---- 右クリックメニュー ----

    func itemMenu(pressed: Entry) -> NSMenu {
        let items = [pressed] + list.selected.filter { $0 !== pressed }
        let paths = items.map(\.fullPath), folders = items.filter(\.isFolder).map(\.fullPath)
        let urls = paths.map { URL(fileURLWithPath: $0) }
        let onDrive = items.contains { $0.drive != nil }
        let menu = NSMenu.manual()

        menu.addItem(ActionItem("開く") {
            if items.count > 1 { self.openTabs(folders) }
            self.openItems(items)
        })
        if folders.isEmpty { menu.addItem(openWithItem(urls)) }
        if !folders.isEmpty {
            menu.addItem(ActionItem("新しいタブで開く") { self.openTabs(folders) })
            menu.addItem(ActionItem("新しいウィンドウで開く") { folders.forEach(self.openWindow) })
        }
        if hits != nil { menu.addItem(ActionItem("ファイルの場所を開く") { self.openLocation(pressed) }) }
        if !folders.isEmpty { menu.addItem(ActionItem("ブックマークに追加") { self.addBookmarks(folders, at: self.bookmarks.count) }) }
        menu.addItem(.separator())
        if !onDrive {
            menu.addItem(ActionItem("切り取り") { self.cutSelected() })
            menu.addItem(ActionItem("コピー") { self.copySelected() })
        }
        if items.count == 1, pressed.isFolder { menu.addItem(ActionItem("このフォルダに貼り付け", enabled: Clipboard.hasFiles) { self.paste(into: pressed.fullPath) }) }
        menu.addItem(ActionItem("パスをコピー") { Clipboard.copyText(paths.joined(separator: "\n")) })
        menu.addItem(.separator())
        if !onDrive {
            menu.addItem(ActionItem("ごみ箱に入れる") { self.deleteSelected() })
            if items.count == 1 { menu.addItem(ActionItem("名前の変更") { self.list.beginRename(pressed) }) }
            menu.addItem(ActionItem("zip に圧縮", enabled: hits == nil) { self.compress(items.map(\.name)) })
            menu.addItem(.separator())
            menu.addItem(NSSharingServicePicker(items: urls).standardShareMenuItem)
        }
        menu.addItem(ActionItem("Finder で表示") { NSWorkspace.shared.activateFileViewerSelecting(urls) })
        menu.addItem(ActionItem("情報を見る") { self.showInfo(paths) })
        return menu
    }

    private func openWithItem(_ urls: [URL]) -> NSMenuItem {
        let menu = NSMenu.manual()
        for app in NSWorkspace.shared.urlsForApplications(toOpen: urls[0]) {
            let item = ActionItem(FileManager.default.displayName(atPath: app.path)) {
                NSWorkspace.shared.open(urls, withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
            }
            let icon = NSWorkspace.shared.icon(forFile: app.path)
            icon.size = NSSize(width: 16, height: 16)
            item.image = icon
            menu.addItem(item)
        }
        let item = NSMenuItem(title: "このアプリケーションで開く", action: nil, keyEquivalent: "")
        item.submenu = menu
        item.isEnabled = menu.numberOfItems > 0
        return item
    }

    private func openTabs(_ folders: [String]) {
        for folder in folders.reversed() { openTab(folder, show: false) }
    }

    func folderMenu() -> NSMenu {
        let menu = NSMenu.manual([ActionItem("最新の情報に更新") { self.refresh() }])
        if atComputer { return menu }
        menu.addItem(ActionItem("貼り付け", enabled: Clipboard.hasFiles) { self.paste() })
        menu.addItem(.separator())
        menu.addItem(ActionItem("新規フォルダ") { self.create("新しいフォルダ", nil) })
        menu.addItem(ActionItem("新規テキスト") { self.create("新規テキスト.txt", Data()) })
        menu.addItem(.separator())
        menu.addItem(ActionItem("Finder で開く") { NSWorkspace.shared.open(URL(fileURLWithPath: self.current)) })
        menu.addItem(ActionItem("ターミナルで開く") {
            NSWorkspace.shared.open([URL(fileURLWithPath: self.current)], withApplicationAt: URL(fileURLWithPath: "/System/Applications/Utilities/Terminal.app"),
                                    configuration: NSWorkspace.OpenConfiguration())
        })
        menu.addItem(ActionItem("情報を見る") { self.showInfo([self.current]) })
        return menu
    }

    func placeMenu(_ place: Place, _ kind: SideList.Kind) -> NSMenu {
        let menu = NSMenu.manual([
            ActionItem("開く") { self.open(place.path) },
            ActionItem("新しいタブで開く") { self.openTab(place.path, show: false) },
            ActionItem("新しいウィンドウで開く") { self.openWindow(place.path) },
            ActionItem("パスをコピー") { Clipboard.copyText(place.path) },
            ActionItem("Finder で表示") { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: place.path)]) },
            ActionItem("情報を見る") { self.showInfo([place.path]) },
            .separator(),
        ])
        switch kind {
        case .bookmarks: menu.addItem(ActionItem("ブックマークから外す") { self.removeBookmark(place.path) })
        case .recent:
            menu.addItem(ActionItem("ブックマークに追加") { self.addBookmarks([place.path], at: self.bookmarks.count) })
            menu.addItem(ActionItem("この一覧から外す") { self.removeRecent(place.path) })
            menu.addItem(ActionItem("最近アクセスしたフォルダを全部外す") { self.removeRecent(nil) })
        case .drives:
            menu.addItem(ActionItem("ブックマークに追加") { self.addBookmarks([place.path], at: self.bookmarks.count) })
            if place.path != "/" { menu.addItem(ActionItem("取り出す") { self.eject(place) }) }
        }
        return menu
    }

    // nil なら全部
    func removeRecent(_ folder: String?) {
        if let folder { RecentFolders.remove(folder) } else { RecentFolders.clear() }
        sidebar.showAll()
    }

    private func eject(_ place: Place) {
        do { try NSWorkspace.shared.unmountAndEjectDevice(at: URL(fileURLWithPath: place.path)) }
        catch { showMessage("取り出せない: \(place.name)\n\(error.localizedDescription)") }
    }

    // ---- 作る、名前を変える ----

    // 作ったばかりの物を選び、名前の入力から始める
    private func create(_ name: String, _ contents: Data?) {
        let folder = current
        start {
            switch await offMain({ Result { try FileOps.create(name, in: folder, contents: contents) } }) {
            case .failure(let error): self.showMessage("作れない: \(error.localizedDescription)")
            case .success(let path):
                await self.readAndSelect([path])
                if let made = self.list.selected.first, made.fullPath == path { self.list.beginRename(made) }
            }
        }
    }

    private func compress(_ names: [String]) {
        let folder = current
        busyText = "圧縮中"
        start {
            let result = await offMain { Result { try FileOps.zip(names, in: folder) } }
            self.busyText = nil
            switch result {
            case .failure(let error): self.showMessage("圧縮できない: \(error.localizedDescription)")
            case .success(let path): if samePath(folder, self.current) { await self.readAndSelect([path]) }
            }
        }
    }

    func renameSelected() {
        let selected = list.selected
        if selected.count == 1 { list.beginRename(selected[0]) }
        else if selected.count > 1 { showMessage("名前を変えられるのは 1 個ずつ。1 個だけ選ぶ。") }
    }

    func rename(_ entry: Entry, to text: String) {
        let name = text.trimmingCharacters(in: .whitespaces)
        if name.isEmpty || name == entry.name { return }
        // 「:」は Finder が「/」に見せるための印で、そのままでは名前にできない
        if name.contains("/") || name.contains(":") || name == "." || name == ".." { return showMessage("名前に使えない文字がある: / :") }
        let change = Change(from: entry.fullPath, to: PathText.join(entry.folder, name))
        if itemExists(change.to) && !samePath(change.from, change.to) { return showMessage("名前を変えられない: \(entry.name)\n同じ名前の物がある。") }
        do { try FileManager.default.moveItem(atPath: change.from, toPath: change.to) }
        catch { return showMessage("名前を変えられない: \(entry.name)\n\(error.localizedDescription)") }
        UndoLog.note(UndoStep(name: "名前の変更", changes: [change]))
        start {
            await Browser.follow([change])
            if samePath(entry.folder, self.current) { await self.readAndSelect([change.to]) }
        }
    }

    // ---- コピー、貼り付け、削除 ----

    private var selectedPaths: [String] { list.selected.map(\.fullPath) }

    func copySelected() {
        if atComputer { return showMessage("ドライブの一覧では使えない。") }
        if selectedPaths.isEmpty { return }
        Clipboard.copyFiles(selectedPaths)
        CutFiles.clear()
        list.needsDisplay = true
    }

    func cutSelected() {
        if atComputer { return showMessage("ドライブの一覧では使えない。") }
        let paths = selectedPaths
        if paths.isEmpty { return }
        Clipboard.copyFiles(paths)
        CutFiles.mark(paths)
        Browser.all.forEach { $0.list.needsDisplay = true }
    }

    func copyPaths() {
        if !selectedPaths.isEmpty { Clipboard.copyText(selectedPaths.joined(separator: "\n")) }
    }

    func paste(into folder: String? = nil) {
        if atComputer && folder == nil { return showMessage("ドライブの一覧では使えない。") }
        let into = folder ?? current
        let paths = Clipboard.files()
        if paths.isEmpty { return showMessage("コピーしたファイルが無い。") }
        let cut = CutFiles.isCurrent
        if !paths.contains(where: itemExists) { return showMessage("\(cut ? "切り取った" : "コピーした")ファイルが、元の場所にもう無い。") }
        start {
            await self.transfer(paths, into: into, move: cut)
            guard cut, CutFiles.isCurrent, !paths.contains(where: itemExists) else { return }
            NSPasteboard.general.clearContents()
            CutFiles.clear()
        }
    }

    // 同じ名前の物があれば聞いてから、移動かコピーをする
    func transfer(_ paths: [String], into: String, move: Bool) async {
        var left = paths
        var replacing: Set<String> = []
        let conflicts = await offMain { FileOps.conflicts(paths, into: into) }
        var answer: NSApplication.ModalResponse?
        for (number, path) in conflicts.enumerated() {
            let alert = NSAlert()
            alert.messageText = "「\(PathText.name(path))」は、もうここにある"
            alert.informativeText = "置き換えると、先にある物はごみ箱へ移る。\n\(into)"
            alert.addButton(withTitle: "置き換える")
            alert.addButton(withTitle: "飛ばす")
            alert.addButton(withTitle: "やめる").keyEquivalent = "\u{1B}"
            alert.showsSuppressionButton = number < conflicts.count - 1
            alert.suppressionButton?.title = "残りの \(conflicts.count - number - 1) 個も同じにする"
            let chosen = answer ?? alert.runModal()
            if alert.suppressionButton?.state == .on { answer = chosen }
            if chosen == .alertFirstButtonReturn { replacing.insert(path) }
            else if chosen == .alertSecondButtonReturn { left.removeAll { $0 == path } }
            else { return }
        }
        if left.isEmpty { return }

        busyText = "\(left.count) 個を\(move ? "移動" : "コピー")中"
        let (going, replaced) = (left, replacing)
        let outcome = await offMain { FileOps.transfer(going, into: into, move: move, replacing: replaced) }
        busyText = nil
        if !outcome.made.isEmpty { UndoLog.note(move ? UndoStep(name: "移動", changes: outcome.changes) : UndoLog.copied) }
        await Browser.follow(outcome.changes)
        let duplicated = !move && left.contains { PathText.isIn($0, into) }
        if duplicated && samePath(into, current) { await readAndSelect(outcome.made) } else { await reload() }
        if let failure = outcome.failureText { showMessage("\(move ? "移動" : "コピー")できない: \(failure)") }
    }

    func deleteSelected() {
        if atComputer { return showMessage("ドライブの一覧では使えない。") }
        let paths = selectedPaths
        if deleting || paths.isEmpty { return }
        deleting = true
        start {
            let outcome = await offMain { FileOps.recycle(paths) }
            self.deleting = false
            if !outcome.changes.isEmpty { UndoLog.note(UndoStep(name: "削除", changes: outcome.changes, isDelete: true)) }
            await self.reload()
            if let failure = outcome.failureText { self.showMessage("削除できない: \(failure)") }
        }
    }

    // ---- 元に戻す ----

    func undo() {
        guard let step = UndoLog.take() else { return showMessage("元に戻す作業が無い。") }
        if step.changes.isEmpty { return showMessage("直前の\(step.name)は元に戻せない。もう 1 回押すと、その前の作業を戻す。") }
        start {
            let (ready, outcome) = await offMain { () -> ([Change], FileOps.Outcome) in
                let ready = step.changes.filter(\.canRevert)
                return (ready, FileOps.restore(ready))
            }
            if ready.isEmpty {
                return self.showMessage(step.isDelete ? "削除した物はごみ箱に無い。もう 1 回押すと、その前の作業を戻す。"
                    : "\(step.name)を元に戻せない。その後で動かされたか、移した先に同じ名前の物があった。")
            }
            let restored = Set(outcome.made)
            await Browser.follow(ready.filter { restored.contains($0.from) }.map { Change(from: $0.to, to: $0.from) })
            let here = outcome.made.filter { PathText.isIn($0, self.current) }
            if !here.isEmpty && !self.isDeep { await self.readAndSelect(here) } else { await self.reload() }
            let missing = step.changes.count - outcome.made.count
            if let failure = outcome.failureText { self.showMessage("\(step.name)を元に戻せない: \(failure)") }
            else if missing > 0 { self.showMessage("\(step.name)のうち \(missing) 個は元に戻せなかった。") }
            // 開いていない所で起きたことは、見ても分からない
            else if here.isEmpty, let first = outcome.made.first {
                self.showMessage("\(step.name)を元に戻した: \(PathText.name(first))\(outcome.made.count > 1 ? " など \(outcome.made.count) 個" : "")")
            }
        }
    }

    // ---- 落とす ----

    func contents(_ info: NSDraggingInfo) -> DragContents {
        if let dragCache, dragCache.number == info.draggingSequenceNumber { return dragCache }
        let fresh = DragContents(info)
        dragCache = fresh
        return fresh
    }

    // そのフォルダへ落とすとどうなるか。受け取れなければ nil。
    // Option か Ctrl でコピー、Shift か ⌘ で移動。どちらも無ければ、同じドライブの中なら移動、別ならコピー
    private func plan(_ info: NSDraggingInfo, into: String?) -> (operation: NSDragOperation, move: Bool)? {
        let held = contents(info)
        guard let into, into != PathText.computer, held.bookmark == nil else { return nil }
        if !held.promises.isEmpty { return (.copy, false) }
        // ドライブは丸ごと動かさない。フォルダは自分の中へは入らない
        if held.paths.isEmpty || held.paths.contains(where: { PathText.isVolumeRoot($0) || PathText.within(into, $0) }) { return nil }
        let keys = NSEvent.modifierFlags, mask = info.draggingSourceOperationMask
        let copies = !keys.intersection([.option, .control]).isEmpty
        if !copies && held.paths.allSatisfy({ PathText.isIn($0, into) }) { return nil } // 同じフォルダへ落としても何もしない
        var move = false
        if !copies {
            let near = held.volumes[into] ?? held.paths.allSatisfy { FileOps.sameVolume($0, into) }
            dragCache?.volumes[into] = near
            move = (near || !keys.intersection([.shift, .command]).isEmpty) && !mask.intersection([.move, .generic]).isEmpty
        }
        // 押しているキーによって、macOS が渡す側の許す操作を 1 つに絞ることがある
        let wanted: [NSDragOperation] = [move ? .move : .copy, .generic, .copy, .link]
        return wanted.first { mask.contains($0) }.map { ($0, move) }
    }

    // mark を枠で囲む。スクロールで隠れた分は within の外へはみ出させない
    func over(_ info: NSDraggingInfo, _ folder: String?, mark: NSRect?, in view: NSView, within: NSView, radius: CGFloat = 4) -> NSDragOperation {
        guard let plan = self.plan(info, into: folder) else {
            dropFrame.area = nil
            return []
        }
        dropFrame.radius = radius
        dropFrame.area = mark.map { dropFrame.convert($0, from: view).intersection(dropFrame.convert(within.bounds, from: within)) }
        return plan.operation
    }

    func drop(_ info: NSDraggingInfo, into folder: String?) -> Bool {
        let plan = self.plan(info, into: folder), held = contents(info)
        endDrop()
        guard let plan, let folder else { return false }
        if !held.promises.isEmpty {
            let queue = OperationQueue()
            for promise in held.promises {
                promise.receivePromisedFiles(atDestination: URL(fileURLWithPath: folder), options: [:], operationQueue: queue) { url, error in
                    guard let error else { return }
                    DispatchQueue.main.async { self.showMessage("受け取れない: \(url.lastPathComponent)\n\(error.localizedDescription)") }
                }
            }
            UndoLog.note(UndoLog.copied)
            return true
        }
        // 渡す側を待たせたまま画面を作り替えない
        start {
            NSApp.activate(ignoringOtherApps: true)
            await self.transfer(held.paths, into: folder, move: plan.move)
        }
        return true
    }

    func endDrop() {
        dropFrame.area = nil
        dragCache = nil
    }

    func openDropped(_ info: NSDraggingInfo, at index: Int) -> Bool {
        let folders = contents(info).folders
        endDrop()
        if folders.isEmpty {
            showMessage("フォルダが入っていない。タブで開けるのはフォルダだけ。")
            return false
        }
        start {
            var at = index
            var first: Tab?
            for folder in folders {
                let count = self.tabs.count
                let opened = self.openTab(folder, show: false, at: at)
                first = first ?? opened
                if self.tabs.count > count { at += 1 } // 既存のタブを使った分は挿入位置を進めない
            }
            if let first { self.show(first) }
        }
        return true
    }
}
