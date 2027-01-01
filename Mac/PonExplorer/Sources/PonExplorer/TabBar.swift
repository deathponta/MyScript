import AppKit

// タブの列。枚数が増えるとタブを縮め、必ず 1 段に収める。右端はフィルタ
final class TabBar: FlippedView {
    static let height: CGFloat = 44
    private static let widest: CGFloat = 210
    private static let compactBelow: CGFloat = 84
    private static let tearDistance: CGFloat = 30 // これだけ離れたら、並べ替えではなく引き出しと見なす

    unowned let browser: Browser
    private let filter = NSPopUpButton(frame: .zero, pullsDown: false)
    private var wheel = WheelSteps()
    private var hovered: Int?
    private var overClose = false
    private var overPlus = false

    private var pressed: Tab?
    private var pressedClose: Tab?
    private var pressedAt = NSPoint.zero
    private var dragging = false
    private var tearing = false
    private var dockTarget: Browser?
    private lazy var ghost = TabGhost()

    // 別の窓のタブか、落としたフォルダが入る位置
    var dockSlot: Int? { didSet { if dockSlot != oldValue { needsDisplay = true } } }

    // ドラッグしたまま載せているタブ。少し待つと切り替わる
    private weak var hoverTab: Tab?
    private var hoverWait: DispatchWorkItem?

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        filter.target = self
        filter.action = #selector(pickFilter)
        filter.toolTip = "選んだ拡張子のファイルだけを表示"
        filter.setAccessibilityLabel("拡張子フィルタ")
        filter.isBordered = false
        filter.font = Fonts.round(12)
        filter.wantsLayer = true
        filter.layer?.cornerRadius = 14
        filter.layer?.borderWidth = 1.5
        addSubview(filter)
        registerForDraggedTypes(DragContents.types)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    // ---- フィルタ ----

    func showChoices() {
        let titles = browser.choices.map(\.label)
        // 検索の途中経過が届くたびに差し替えると、開いているメニューから選びにくい
        if filter.itemArray.map(\.title) != titles {
            filter.removeAllItems()
            titles.forEach { filter.menu?.addItem(withTitle: $0, action: nil, keyEquivalent: "") }
        }
        filter.selectItem(at: browser.choices.firstIndex { $0.fileExtension == browser.tab.fileExtension } ?? 0)
    }

    @objc private func pickFilter() {
        let index = filter.indexOfSelectedItem
        if browser.choices.indices.contains(index) { browser.pickFilter(browser.choices[index].fileExtension) }
    }

    func paint() {
        filter.layer?.backgroundColor = browser.theme[.boxBack].cgColor
        filter.layer?.borderColor = browser.theme[.boxEdge].cgColor
        filter.appearance = NSAppearance(named: Palette.wantsDarkTitle(browser.theme.rgb(.boxBack)) ? .darkAqua : .aqua)
        needsDisplay = true
    }

    // ---- 並び ----

    private static let left: CGFloat = 12
    private var right: CGFloat { bounds.width - 12 - 150 - 66 - 12 }
    private var tabWidth: CGFloat { min(TabBar.widest, max(1, right - TabBar.left - 42) / CGFloat(max(1, browser.tabs.count))) }

    private func area(_ index: Int) -> NSRect { NSRect(x: TabBar.left + CGFloat(index) * tabWidth, y: 7, width: tabWidth, height: bounds.height - 7) }
    private func closeArea(_ index: Int) -> NSRect { NSRect(x: area(index).maxX - 27, y: area(index).midY - 9, width: 18, height: 18) }
    private var plusArea: NSRect { NSRect(x: area(browser.tabs.count).minX + 6, y: 8, width: 32, height: 32) }
    private var isCompact: Bool { tabWidth < TabBar.compactBelow }

    private func index(at point: NSPoint) -> Int? { browser.tabs.indices.first { area($0).contains(point) } }

    func tab(at point: NSPoint) -> Tab? { index(at: point).map { browser.tabs[$0] } }

    // 入る位置は、一番近いタブの境目
    func slot(_ point: NSPoint) -> Int { min(max(Int(((point.x - TabBar.left) / tabWidth).rounded()), 0), browser.tabs.count) }

    override func layout() {
        super.layout()
        filter.frame = NSRect(x: bounds.width - 162, y: 7, width: 150, height: 28)
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.sodaShade])
        for (index, tab) in browser.tabs.enumerated() {
            let area = self.area(index), isCurrent = tab === browser.tab
            if isCurrent || index == hovered {
                let body = NSRect(x: area.minX, y: area.minY, width: area.width - 2, height: area.height + 14)
                NSGraphicsContext.saveGraphicsState()
                bounds.clip()
                body.fill(theme[isCurrent ? .soda : .tabHover], radius: 13)
                NSGraphicsContext.restoreGraphicsState()
            }
            let iconX = isCompact ? area.midX - 10 : area.minX + 12
            Icons.folder.draw(in: NSRect(x: iconX, y: area.midY - 10, width: 20, height: 20), alpha: 1)
            if isCompact { continue }
            tab.name.draw(in: NSRect(x: area.minX + 39, y: area.minY, width: area.width - 39 - 30, height: area.height),
                          Fonts.round(13, bold: isCurrent), theme[.onSoda])
            let close = closeArea(index)
            if index == hovered && overClose { close.fill(theme[.cherry], radius: 9) }
            cross(close.insetBy(dx: 5.5, dy: 5.5), index == hovered && overClose ? .white : theme[.onSoda])
        }
        if overPlus { plusArea.fill(theme[.tabHover], radius: 12) }
        let middle = NSPoint(x: plusArea.midX, y: plusArea.midY)
        line([(NSPoint(x: middle.x - 6, y: middle.y), NSPoint(x: middle.x + 6, y: middle.y)),
              (NSPoint(x: middle.x, y: middle.y - 6), NSPoint(x: middle.x, y: middle.y + 6))], theme[.onSoda], 2.4)
        "フィルタ".draw(in: NSRect(x: bounds.width - 228, y: 7, width: 60, height: 28), Fonts.round(13), theme[.onSoda], .right)
        if let dockSlot {
            NSRect(x: max(0, TabBar.left + CGFloat(dockSlot) * tabWidth - 2), y: 9, width: 4, height: bounds.height - 11).fill(theme[.headerMark], radius: 2)
        }
    }

    // ---- ポインター ----

    override func mouseMoved(with event: NSEvent) {
        let at = point(event)
        hovered = index(at: at)
        overClose = !isCompact && hovered.map { closeArea($0).contains(at) } == true
        overPlus = plusArea.contains(at)
        toolTip = overPlus ? "新しいタブ (⌘T)" : overClose ? "タブを閉じる (⌘W)" : hovered.map { browser.tabs[$0].folder }
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        (hovered, overClose, overPlus) = (nil, false, false)
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        let at = point(event)
        if plusArea.contains(at) { return browser.newTab() }
        guard let index = self.index(at: at) else { return }
        let target = browser.tabs[index]
        if !isCompact && closeArea(index).contains(at) {
            pressedClose = target
            return
        }
        browser.show(target)
        (pressed, pressedAt) = (target, at)
    }

    override func mouseDragged(with event: NSEvent) {
        guard let pressed else { return }
        let at = point(event)
        dragging = dragging || dragged(pressedAt, at)
        if !dragging { return }
        let screen = NSEvent.mouseLocation
        let under = findDock(screen)
        if under?.browser !== dockTarget { dockTarget?.tabBar.dockSlot = nil }
        dockTarget = under?.browser
        dockTarget?.tabBar.dockSlot = under?.slot
        // 1 枚しか無い窓から引き出しても、同じ窓が出来るだけなので何もしない
        tearing = browser.tabs.count > 1 && !bounds.insetBy(dx: -TabBar.tearDistance, dy: -TabBar.tearDistance).contains(at)
        if tearing || dockTarget != nil {
            ghost.show(pressed.name, dockTarget != nil ? "離すとこのウィンドウに入る" : "離すと新しいウィンドウで開く", at: screen, browser.theme)
        } else {
            ghost.orderOut(nil)
            browser.moveTab(pressed, to: min(max(Int((at.x - TabBar.left) / tabWidth), 0), browser.tabs.count - 1))
        }
    }

    override func mouseUp(with event: NSEvent) {
        if let target = pressedClose {
            pressedClose = nil
            if let index = browser.tabs.firstIndex(where: { $0 === target }), closeArea(index).contains(point(event)) { browser.close(target) }
            return
        }
        let (moved, tear, dock, slot) = (pressed, tearing, dockTarget, dockTarget?.tabBar.dockSlot)
        cancelDrag()
        guard let moved, browser.tabs.contains(where: { $0 === moved }) else { return }
        if let dock, let slot { browser.dock(moved, into: dock, at: slot) } else if tear { browser.tearOff(moved, at: NSEvent.mouseLocation) }
    }

    var isDragging: Bool { dragging }

    func cancelDrag() {
        dockTarget?.tabBar.dockSlot = nil
        (pressed, dragging, tearing, dockTarget) = (nil, false, false, nil)
        ghost.orderOut(nil)
    }

    // ポインターの下にある別の窓の、タブの列。タイトルバーの上でも受け取る
    private func findDock(_ screen: NSPoint) -> (browser: Browser, slot: Int)? {
        guard let window = NSApp.orderedWindows.first(where: { $0 is BrowserWindow && $0.isVisible && $0.frame.contains(screen) }) as? BrowserWindow,
              let other = window.browser, other !== browser else { return nil }
        let at = other.tabBar.convert(window.convertPoint(fromScreen: screen), from: nil)
        if at.y < -TabBar.tearDistance || at.y > TabBar.height || other.tabs.isEmpty { return nil }
        return (other, other.tabBar.slot(at))
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        guard let target = tab(at: point(event)) else { return nil }
        return .manual([
            ActionItem("新しいタブ") { self.browser.newTab() },
            ActionItem("タブを複製") { self.browser.duplicate(target) },
            ActionItem("タブを閉じる") { self.browser.close(target) },
            ActionItem("他のタブを閉じる") { self.browser.closeOthers(target) },
        ])
    }

    // 奥へ回すと左、手前へ回すと右
    override func scrollWheel(with event: NSEvent) {
        let steps = wheel.take(event)
        if steps == 0 || pressed != nil { return }
        browser.pickTab(min(max(browser.position(browser.tab) - steps, 0), browser.tabs.count - 1))
    }

    // ---- フォルダは落とすと新しいタブで開き、ファイルはそのタブのフォルダへ入る ----

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { draggingUpdated(sender) }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        let at = convert(sender.draggingLocation, from: nil)
        let index = self.index(at: at), over = index.map { browser.tabs[$0] }
        if browser.contents(sender).onlyFiles {
            dockSlot = nil
            wait(over)
            return browser.over(sender, over?.folder, mark: index.map(area), in: self, within: self)
        }
        browser.dropFrame.area = nil
        wait(browser.contents(sender).bookmark == nil ? over : nil)
        dockSlot = slot(at)
        let mask = sender.draggingSourceOperationMask
        return [.link, .generic, .copy, .move].first { mask.contains($0) } ?? []
    }

    override func draggingExited(_ sender: NSDraggingInfo?) { leave() }
    override func draggingEnded(_ sender: NSDraggingInfo) { leave() }

    private func leave() {
        dockSlot = nil
        wait(nil)
        browser.dropFrame.area = nil
    }

    private func wait(_ over: Tab?) {
        let next = over === browser.tab ? nil : over
        if next === hoverTab { return }
        hoverWait?.cancel()
        hoverTab = next
        guard let next else { return }
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.hoverTab === next else { return }
            self.hoverTab = nil
            if self.browser.tabs.contains(where: { $0 === next }) { self.browser.show(next) }
        }
        hoverWait = work
        // ドラッグの間も動くよう、どのモードでも回るキューに載せる
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5, execute: work)
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let at = convert(sender.draggingLocation, from: nil)
        let onlyFiles = browser.contents(sender).onlyFiles, folder = tab(at: at)?.folder, index = slot(at)
        leave()
        return onlyFiles ? browser.drop(sender, into: folder) : browser.openDropped(sender, at: index)
    }
}

func cross(_ area: NSRect, _ color: NSColor) {
    line([(NSPoint(x: area.minX, y: area.minY), NSPoint(x: area.maxX, y: area.maxY)),
          (NSPoint(x: area.maxX, y: area.minY), NSPoint(x: area.minX, y: area.maxY))], color, 2)
}

func line(_ parts: [(from: NSPoint, to: NSPoint)], _ color: NSColor, _ width: CGFloat) {
    let path = NSBezierPath()
    for part in parts {
        path.move(to: part.from)
        path.line(to: part.to)
    }
    path.lineWidth = width
    path.lineCapStyle = .round
    path.lineJoinStyle = .round
    color.setStroke()
    path.stroke()
}

// タブを外へ引き出している間、ポインターに付いて動く札
private final class TabGhost: NSPanel {
    private final class Card: FlippedView {
        var name = "", hint = ""
        var theme: Theme?

        override func draw(_ dirtyRect: NSRect) {
            guard let theme else { return }
            bounds.fill(theme[.soda], radius: 13)
            bounds.stroke(theme[.cherry], radius: 13, width: 2)
            Icons.folder.draw(in: NSRect(x: 12, y: 8, width: 20, height: 20), alpha: 1)
            name.draw(in: NSRect(x: 39, y: 8, width: bounds.width - 51, height: 20), Fonts.round(13, bold: true), theme[.onSoda])
            hint.draw(in: NSRect(x: 12, y: 31, width: bounds.width - 24, height: 16), Fonts.round(11), theme[.onSoda])
        }
    }

    private let card = Card(frame: NSRect(x: 0, y: 0, width: 220, height: 54))

    init() {
        super.init(contentRect: NSRect(x: 0, y: 0, width: 220, height: 54), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        isOpaque = false
        backgroundColor = .clear
        ignoresMouseEvents = true
        level = .popUpMenu
        isReleasedWhenClosed = false
        contentView = card
    }

    func show(_ name: String, _ hint: String, at screen: NSPoint, _ theme: Theme) {
        (card.name, card.hint, card.theme) = (name, hint, theme)
        card.needsDisplay = true
        setFrameTopLeftPoint(NSPoint(x: screen.x + 14, y: screen.y - 14))
        orderFront(nil)
    }
}
