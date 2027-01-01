import AppKit

// キーとマウスの横ボタンを、中の部品より先に受ける窓
final class BrowserWindow: NSWindow {
    weak var browser: Browser?

    override func sendEvent(_ event: NSEvent) {
        switch event.type {
        case .keyDown: if browser?.handleKey(event) == true { return }
        case .leftMouseDown, .rightMouseDown: browser?.leaveField(event)
        case .otherMouseDown: if browser?.handleOtherButton(event) == true { return }
        default: break
        }
        super.sendEvent(event)
    }

    // ⌘ と Ctrl の組み合わせは、メニューバーより先にここへ届く
    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        event.type == .keyDown && isKeyWindow && browser?.handleKey(event) == true || super.performKeyEquivalent(with: event)
    }
}

extension Browser {
    // 文字の欄の外を押したら、入力を終える。ボタンを押しただけでは、macOS は欄を離れたことにしない
    func leaveField(_ event: NSEvent) {
        guard let editor = window.firstResponder as? NSTextView, let field = editor.delegate as? NSView, let content = window.contentView else { return }
        let at = content.superview?.convert(event.locationInWindow, from: nil) ?? event.locationInWindow
        if content.hitTest(at)?.isDescendant(of: field) != true { window.makeFirstResponder(list) }
    }

    // 中ボタン: タブなら閉じ、フォルダなら新しいタブで開いて切り替える。横ボタン: 戻ると進む
    func handleOtherButton(_ event: NSEvent) -> Bool {
        list.stopRenameTimer()
        let at = event.locationInWindow
        switch event.buttonNumber {
        case 3: goBack()
        case 4: goForward()
        case 2:
            let onBar = tabBar.convert(at, from: nil), onAddress = address.convert(at, from: nil), onList = list.convert(at, from: nil)
            if tabBar.bounds.contains(onBar) {
                if let target = tabBar.tab(at: onBar) { close(target) }
            } else if let folder = address.folder(at: onAddress) ?? sidebar.place(at: at)?.path {
                openTab(folder, show: true)
            } else if list.visibleRect.contains(onList), let index = list.index(at: onList), list.rows[index].isFolder {
                openTab(list.rows[index].fullPath, show: true)
            } else { return false }
        default: return false
        }
        return true
    }

    // Windows 版の Ctrl は ⌘ に当たる。文字を打っていない時は Ctrl でも同じに動く
    func handleKey(_ event: NSEvent) -> Bool {
        list.stopRenameTimer()
        let flags = event.modifierFlags.intersection([.command, .control, .option, .shift])
        let key = event.charactersIgnoringModifiers?.lowercased() ?? ""
        let special = event.specialKey
        if list.isBanding {
            if key == "\u{1B}" { list.cancelBand() }
            return true
        }
        if key == "\u{1B}" && tabBar.isDragging {
            tabBar.cancelDrag()
            return true
        }

        let typing = window.firstResponder is NSText
        let shift = flags.contains(.shift)
        let primary = !flags.contains(.option) && (flags.contains(.command) || flags.contains(.control) && !typing)

        // ブラウザと同じキー。⌘9 は枚数に関係なく右端
        if flags.contains(.control), special == .tab || special == .backTab {
            stepTab(shift ? -1 : 1)
            return true
        }
        if primary {
            switch (key, shift) {
            case ("t", false): newTab()
            case ("t", true): reopenTab()
            case ("w", false): close(tab)
            case ("9", false): pickTab(tabs.count - 1)
            case ("1", false), ("2", false), ("3", false), ("4", false), ("5", false), ("6", false), ("7", false), ("8", false): pickTab(Int(key)! - 1)
            case ("f", false), ("e", false): search.focus()
            case ("l", false): address.beginEdit()
            case ("r", false): refresh()
            case ("[", false): goBack()
            case ("]", false): goForward()
            default:
                switch special {
                case .pageDown?: stepTab(1)
                case .pageUp?: stepTab(-1)
                default: return !typing && !(window.firstResponder is SideList) && fileKey(event, key, special, shift)
                }
            }
            return true
        }

        if flags == .option && !typing {
            switch special {
            case .leftArrow?: goBack()
            case .rightArrow?: goForward()
            case .upArrow?: goUp()
            default:
                // Option を押していると文字が変わるので、キーの場所で見る
                if event.keyCode != 2 { return false } // D
                address.beginEdit()
            }
            return true
        }
        if !flags.isEmpty { return false }
        switch special {
        case .f3?: search.focus()
        case .f4?: address.beginEdit()
        case .f5?: refresh()
        case .f2? where !typing: renameSelected()
        case .deleteForward? where !typing && !(window.firstResponder is SideList): if !event.isARepeat { deleteSelected() }
        default: return false
        }
        return true
    }

    // 文字の欄と左の欄を操作している間は呼ばれない
    private func fileKey(_ event: NSEvent, _ key: String, _ special: NSEvent.SpecialKey?, _ shift: Bool) -> Bool {
        let action: () -> Void
        switch (key, shift) {
        case ("c", false): action = copySelected
        case ("c", true): action = copyPaths
        case ("x", false): action = cutSelected
        case ("v", false): action = { self.paste() }
        case ("z", false): action = undo
        case ("d", false): action = deleteSelected
        default:
            if special == .upArrow && !shift { action = goUp }
            else if special == .delete || special == .backspace { action = deleteSelected }
            else { return false }
        }
        if !event.isARepeat { action() }
        return true
    }

    // ---- 位置と大きさ ----

    func place(_ settings: Settings, like source: Browser?, at screen: NSPoint?) {
        if let source, let screen {
            // タブがポインターの真下に来る
            let size = source.normalFrame.size
            window.setFrame(Browser.reachable(NSRect(x: screen.x - 90, y: screen.y + 50 - size.height, width: size.width, height: size.height)), display: false)
            normalFrame = window.frame
            return
        }
        if let place = settings.place {
            window.setFrame(Browser.reachable(NSRect(x: place.x, y: place.y, width: place.width, height: place.height)), display: false)
        } else {
            window.setContentSize(NSSize(width: max(720, settings.width), height: max(400, settings.height)))
            window.center()
            window.setFrame(Browser.reachable(window.frame), display: false)
        }
        normalFrame = window.frame
        if settings.maximized && !window.isZoomed { window.zoom(nil) }
    }

    // モニターを外したり解像度を下げたりして、つかめない所へ出そうな時だけ、近いモニターの中へ寄せる
    static func reachable(_ frame: NSRect) -> NSRect {
        let corners = [NSPoint(x: frame.minX + 24, y: frame.maxY - 16), NSPoint(x: frame.maxX - 24, y: frame.maxY - 16)]
        let screens = NSScreen.screens.map(\.visibleFrame)
        func shared(_ screen: NSRect) -> CGFloat {
            let common = screen.intersection(frame)
            return common.width * common.height
        }
        guard let work = screens.max(by: { shared($0) < shared($1) }) else { return frame }
        if corners.allSatisfy({ corner in screens.contains { $0.contains(corner) } }) && frame.height <= work.height { return frame }
        let size = NSSize(width: min(frame.width, work.width), height: min(frame.height, work.height))
        return NSRect(x: min(max(frame.minX, work.minX), work.maxX - size.width), y: min(max(frame.minY, work.minY), work.maxY - size.height),
                      width: size.width, height: size.height)
    }
}

// 窓の中身。部品を並べ、背景とステータスを描く
final class RootView: FlippedView {
    unowned let browser: Browser
    private let back: ActionButton
    private let forward: ActionButton
    private let up: ActionButton
    private let refresh: ActionButton
    private let gear: ActionButton
    private let views: [(button: ActionButton, mode: ViewMode)]
    private let messageLabel = NSTextField(wrappingLabelWithString: "")
    private let messageBox = NSBox()
    private let splitter: Splitter
    private let main: MainPanel
    private let popover = NSPopover()

    var status = "" { didSet { if status != oldValue { needsDisplay = true } } }
    var emptyText: String? { didSet { main.emptyText = emptyText } }

    init(_ browser: Browser) {
        self.browser = browser
        back = ActionButton(symbol: "arrow.left", "戻る (Option+←)") { [unowned browser] in browser.goBack() }
        forward = ActionButton(symbol: "arrow.right", "進む (Option+→)") { [unowned browser] in browser.goForward() }
        up = ActionButton(symbol: "arrow.up", "上のフォルダへ (Option+↑)") { [unowned browser] in browser.goUp() }
        refresh = ActionButton(symbol: "arrow.clockwise", "更新 (F5)") { [unowned browser] in browser.refresh() }
        gear = ActionButton(symbol: "gearshape", "設定") { [unowned browser] in browser.root.showSettings() }
        views = [
            (ActionButton(symbol: "list.bullet.indent", "一覧表示 (⌘+ホイール)") { [unowned browser] in browser.switchView(.compact) }, .compact),
            (ActionButton(symbol: "list.bullet", "詳細表示 (⌘+ホイール)") { [unowned browser] in browser.switchView(.details) }, .details),
            (ActionButton(symbol: "square.grid.2x2", "サムネイル表示 (⌘+ホイール)") { [unowned browser] in browser.switchView(.thumbnails) }, .thumbnails),
        ]
        splitter = Splitter(browser)
        main = MainPanel(browser)
        super.init(frame: .zero)
        messageLabel.font = Fonts.round(13)
        messageLabel.isSelectable = false
        messageBox.boxType = .custom
        messageBox.borderWidth = 0
        messageBox.cornerRadius = 12
        messageBox.isHidden = true
        addSubview(browser.tabBar)
        for button in [back, forward, up, refresh, gear] + views.map(\.button) { addSubview(button) }
        for part in [browser.search, browser.address, messageBox, messageLabel, browser.sidebar, splitter, main, browser.dropFrame] as [NSView] { addSubview(part) }
        messageLabel.isHidden = true
        popover.behavior = .transient
        popover.delegate = browser.panel
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    func showButtons() {
        back.isEnabled = !browser.tab.back.isEmpty
        forward.isEnabled = !browser.tab.forward.isEmpty
        up.isEnabled = !browser.atComputer
        needsDisplay = true
    }

    func showMessage() {
        messageLabel.stringValue = browser.message ?? ""
        messageLabel.isHidden = browser.message == nil
        messageBox.isHidden = browser.message == nil
        needsLayout = true
    }

    private func showSettings() {
        if popover.isShown { return popover.close() }
        popover.contentViewController = browser.panel
        popover.appearance = NSAppearance(named: .aqua)
        browser.panel.prepare()
        popover.show(relativeTo: gear.bounds, of: gear, preferredEdge: .maxY)
    }

    func relayoutMain() {
        main.needsLayout = true
        layoutSubtreeIfNeeded()
    }

    func closeSettings() { popover.close() }

    func paint() {
        let theme = browser.theme
        for button in [back, forward, up, refresh, gear] + views.map(\.button) { button.contentTintColor = theme[.onSoda] }
        messageBox.fillColor = theme[.cherryPale]
        messageLabel.textColor = theme[.ink]
        browser.tabBar.paint()
        browser.address.paint()
        browser.search.paint()
        browser.sidebar.showCurrent()
        for part in [self, splitter, main, browser.header, browser.list] as [NSView] { part.needsDisplay = true }
    }

    override func layout() {
        super.layout()
        browser.tabBar.frame = NSRect(x: 0, y: 0, width: bounds.width, height: TabBar.height)
        let inside = NSRect(x: 12, y: TabBar.height + 10, width: max(0, bounds.width - 24), height: 38)
        for (index, button) in [back, forward, up, refresh].enumerated() {
            button.frame = NSRect(x: inside.minX + CGFloat(index) * 42, y: inside.minY, width: 38, height: 38)
        }
        gear.frame = NSRect(x: inside.maxX - 38, y: inside.minY, width: 38, height: 38)
        let left = inside.minX + 4 * 42 + 4, right = gear.frame.minX - 8
        let searchWidth = min(max((right - left) / 3, 250), 360)
        browser.search.frame = NSRect(x: right - searchWidth, y: inside.minY, width: searchWidth, height: 38)
        browser.address.frame = NSRect(x: left, y: inside.minY, width: max(0, right - searchWidth - 10 - left), height: 38)

        var top = inside.maxY + 10
        if !messageBox.isHidden {
            let width = inside.width - 28
            let height = messageLabel.sizeThatFits(NSSize(width: width, height: 1000)).height
            messageBox.frame = NSRect(x: inside.minX, y: top, width: inside.width, height: height + 16)
            messageLabel.frame = NSRect(x: inside.minX + 14, y: top + 8, width: width, height: height)
            top = messageBox.frame.maxY + 10
        }

        let bottom = bounds.height - 42
        let height = max(0, bottom - top)
        let side = min(browser.sidebar.width, max(Sidebar.narrowest, inside.width - 312))
        browser.sidebar.frame = NSRect(x: inside.minX, y: top, width: side, height: height)
        splitter.frame = NSRect(x: inside.minX + side, y: top, width: 12, height: height)
        main.frame = NSRect(x: inside.minX + side + 12, y: top, width: max(0, inside.width - side - 12), height: height)
        for (index, view) in views.enumerated() {
            view.button.frame = NSRect(x: inside.maxX - CGFloat(views.count - index) * 40, y: bottom + 7, width: 36, height: 28)
        }
        browser.dropFrame.frame = bounds
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.soda])
        for view in views where view.mode == browser.list.mode { view.button.frame.fill(theme[.sodaShade], radius: 10) }
        status.draw(in: NSRect(x: 22, y: bounds.height - 35, width: max(0, bounds.width - 22 - 150), height: 28), Fonts.round(12), theme[.onSoda])
    }
}

// 左の欄と一覧の間の、幅を変える棒
private final class Splitter: FlippedView {
    unowned let browser: Browser
    private var pointed = false
    private var grabbed: CGFloat = 0

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        toolTip = "ドラッグで幅を変更"
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    override func resetCursorRects() { addCursorRect(bounds, cursor: .resizeLeftRight) }

    override func draw(_ dirtyRect: NSRect) {
        NSRect(x: bounds.midX - 2, y: bounds.midY - 22, width: 4, height: 44).fill(browser.theme[pointed ? .cherry : .sodaEdge], radius: 2)
    }

    override func mouseEntered(with event: NSEvent) {
        pointed = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        pointed = false
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) { grabbed = event.locationInWindow.x - browser.sidebar.frame.width }

    override func mouseDragged(with event: NSEvent) {
        browser.sidebar.width = event.locationInWindow.x - grabbed
        superview?.needsLayout = true
    }
}

// 見出しと一覧を載せた、右の大きい欄
private final class MainPanel: FlippedView {
    unowned let browser: Browser
    private let scroll = FileScrollView()

    var emptyText: String? { didSet { if emptyText != oldValue { needsDisplay = true } } }

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.hasHorizontalScroller = true
        scroll.autohidesScrollers = true
        scroll.scrollerStyle = .overlay
        scroll.documentView = browser.list
        addSubview(browser.header)
        addSubview(scroll)
        registerForDraggedTypes(DragContents.types)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    override func layout() {
        super.layout()
        let inside = NSRect(x: 7, y: 7, width: max(0, bounds.width - 14), height: max(0, bounds.height - 14))
        let head = browser.list.mode == .details ? ListHeader.height : 0
        browser.header.frame = NSRect(x: inside.minX, y: inside.minY, width: inside.width, height: ListHeader.height)
        scroll.frame = NSRect(x: inside.minX, y: inside.minY + head, width: inside.width, height: max(0, inside.height - head))
        let offset = browser.list.offset
        browser.list.relayout()
        browser.list.offset = offset
        browser.header.needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.panelBack], radius: 18)
        bounds.stroke(theme[.panelEdge], radius: 18)
        guard let emptyText else { return }
        Icons.folder.draw(in: NSRect(x: bounds.midX - 48, y: bounds.midY - 62, width: 96, height: 96), alpha: 0.6)
        emptyText.draw(in: NSRect(x: 20, y: bounds.midY + 40, width: bounds.width - 40, height: 20), Fonts.round(14), theme[.panelInkSoft], .center)
    }

    // フォルダの行の上ならその中、他は今のフォルダ
    private func target(_ info: NSDraggingInfo) -> (folder: String, row: Int?) {
        let list = browser.list, at = list.convert(info.draggingLocation, from: nil)
        guard list.visibleRect.contains(at), let index = list.index(at: at), list.rows[index].isFolder else { return (browser.current, nil) }
        return (list.rows[index].fullPath, index)
    }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { draggingUpdated(sender) }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        let (folder, row) = target(sender)
        if let row { return browser.over(sender, folder, mark: browser.list.frame(of: row), in: browser.list, within: self) }
        return browser.over(sender, folder, mark: bounds, in: self, within: self, radius: 18)
    }

    override func draggingExited(_ sender: NSDraggingInfo?) { browser.dropFrame.area = nil }
    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool { browser.drop(sender, into: target(sender).folder) }
}
