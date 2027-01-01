import AppKit

struct Place: Equatable {
    let name: String
    let path: String
}

// 左の欄。ブックマーク、最近アクセスしたフォルダ、ドライブ
final class Sidebar: FlippedView {
    static let narrowest: CGFloat = 140, widest: CGFloat = 600

    unowned let browser: Browser
    var width: CGFloat = 230 { didSet { width = min(max(width, Sidebar.narrowest), Sidebar.widest) } }
    var drives: [Place] = []

    private lazy var bookmarkList = SideList(browser, .bookmarks)
    private lazy var recentList = SideList(browser, .recent)
    private lazy var driveList = SideList(browser, .drives)
    private lazy var scrolls = [bookmarkList, recentList, driveList].map(Sidebar.scroll)
    private(set) var recentClosed = false
    private(set) var drivesClosed = false
    private var recentHead = NSRect.zero
    private var drivesHead = NSRect.zero

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        scrolls.forEach(addSubview)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    private static func scroll(_ list: SideList) -> NSScrollView {
        let scroll = ThinScrollView()
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.scrollerStyle = .overlay
        scroll.documentView = list
        return scroll
    }

    func setClosed(recent: Bool, drives: Bool) {
        (recentClosed, drivesClosed) = (recent, drives)
        needsLayout = true
    }

    func showAll() {
        bookmarkList.places = browser.bookmarks.map { Place(name: PathText.name($0), path: $0) }
        recentList.places = RecentFolders.items.map { Place(name: PathText.name($0), path: $0) }
        driveList.places = drives
        needsLayout = true
        showCurrent()
    }

    // 押した行が先頭へ動くと、続けて押した時に別のフォルダが開く。ポインターが離れるまで並べ替えない
    func recentChanged() {
        if !recentList.isPointed { showAll() }
    }

    func showCurrent() {
        needsDisplay = true
        for list in [bookmarkList, recentList, driveList] { list.needsDisplay = true }
    }

    override func layout() {
        super.layout()
        let inside = bounds.insetBy(dx: 9, dy: 9)
        let rows = bounds.height - 125 // 見出し 3 つと余白を除いた高さ。低い窓でも、ブックマークの行が残るようにする
        let recentHeight = recentClosed ? 0 : min(recentList.wanted, min(max(rows * 0.3, 24), 250))
        let drivesHeight = drivesClosed ? 0 : min(driveList.wanted, min(max(rows * 0.4, 24), 180))
        var y = inside.maxY - drivesHeight
        scrolls[2].frame = NSRect(x: inside.minX, y: y, width: inside.width, height: drivesHeight)
        y -= 26
        drivesHead = NSRect(x: inside.minX, y: y, width: inside.width, height: 24)
        y -= recentHeight + 6
        scrolls[1].frame = NSRect(x: inside.minX, y: y, width: inside.width, height: recentHeight)
        y -= 26
        recentHead = NSRect(x: inside.minX, y: y, width: inside.width, height: 24)
        let top = inside.minY + 26
        scrolls[0].frame = NSRect(x: inside.minX, y: top, width: inside.width, height: max(0, y - 6 - top))
        for list in [bookmarkList, recentList, driveList] { list.relayout() }
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.panelBack], radius: 18)
        bounds.stroke(theme[.panelEdge], radius: 18)
        let font = Fonts.round(13, bold: true)
        "ブックマーク".draw(in: NSRect(x: 17, y: 10, width: bounds.width - 30, height: 22), font, theme[.panelInk])
        for (area, title, isClosed) in [(recentHead, "最近アクセスしたフォルダ", recentClosed), (drivesHead, "ドライブ", drivesClosed)] {
            title.draw(in: NSRect(x: area.minX + 8, y: area.minY, width: area.width - 32, height: area.height), font, theme[.panelInk])
            let x = area.maxX - 16, y = area.midY
            let arrow = isClosed ? [(NSPoint(x: x - 2, y: y - 4), NSPoint(x: x + 2, y: y)), (NSPoint(x: x + 2, y: y), NSPoint(x: x - 2, y: y + 4))]
                : [(NSPoint(x: x - 4, y: y - 2), NSPoint(x: x, y: y + 2)), (NSPoint(x: x, y: y + 2), NSPoint(x: x + 4, y: y - 2))]
            line(arrow.map { (from: $0.0, to: $0.1) }, theme[.panelArrow], 2)
        }
    }

    override func mouseDown(with event: NSEvent) {
        let at = point(event)
        if recentHead.contains(at) { recentClosed.toggle() } else if drivesHead.contains(at) { drivesClosed.toggle() } else { return }
        needsLayout = true
    }

    func place(at window: NSPoint) -> Place? {
        for list in [bookmarkList, recentList, driveList] {
            guard let scroll = list.enclosingScrollView, scroll.bounds.contains(scroll.convert(window, from: nil)) else { continue }
            return list.index(at: list.convert(window, from: nil)).map { list.places[$0] }
        }
        return nil
    }
}

final class SideList: FlippedView, NSDraggingSource {
    enum Kind { case bookmarks, recent, drives }

    private static let rowHeight: CGFloat = 24

    unowned let browser: Browser
    private let kind: Kind
    private var hovered: Int?
    private var overRemove = false
    private var lead: Int? // 矢印キーで動く行
    private var pressed: Int?
    private var pressedRemove = false
    private var pressedAt = NSPoint.zero
    private var carried: Place?
    private var dropSlot: Int? { didSet { needsDisplay = true } }
    private(set) var isPointed = false

    var places: [Place] = [] {
        didSet {
            if places == oldValue { return }
            (hovered, lead, pressed) = (nil, nil, nil)
            relayout()
        }
    }

    init(_ browser: Browser, _ kind: Kind) {
        self.browser = browser
        self.kind = kind
        super.init(frame: .zero)
        setAccessibilityLabel(kind == .bookmarks ? "ブックマーク" : kind == .recent ? "最近アクセスしたフォルダ" : "ドライブ")
        registerForDraggedTypes(DragContents.types)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    var wanted: CGFloat { CGFloat(places.count) * SideList.rowHeight }

    func relayout() {
        guard let clip = enclosingScrollView?.contentSize else { return }
        setFrameSize(NSSize(width: clip.width, height: max(clip.height, wanted)))
        needsDisplay = true
    }

    private func area(_ index: Int) -> NSRect { NSRect(x: 0, y: CGFloat(index) * SideList.rowHeight, width: bounds.width, height: SideList.rowHeight) }
    private func removeArea(_ index: Int) -> NSRect { NSRect(x: bounds.width - 25, y: area(index).midY - 9, width: 18, height: 18) }

    func index(at point: NSPoint) -> Int? {
        let index = Int(floor(point.y / SideList.rowHeight))
        return places.indices.contains(index) && bounds.contains(point) ? index : nil
    }

    private func icon(_ place: Place) -> NSImage {
        // つながらないネットワークの場所を、絵のためだけに待たない
        if kind != .drives && place.path.hasPrefix("/Volumes/") { return Icons.folder }
        return Icons.icon(path: place.path)
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        if places.isEmpty && kind == .bookmarks {
            "フォルダをここへドラッグするか、アドレスバーの星を押すと並ぶ。".draw(in: NSRect(x: 8, y: 4, width: bounds.width - 16, height: 80), Fonts.round(12), theme[.panelInkSoft], lines: 4, prose: true)
        }
        for (index, place) in places.enumerated() where area(index).intersects(dirtyRect) {
            let area = self.area(index), isCurrent = samePath(place.path, browser.current)
            if isCurrent {
                area.fill(theme[.cherryPale], radius: 12)
                area.stroke(theme[.panelPickEdge], radius: 12)
            } else if index == hovered { area.fill(theme[.panelHover], radius: 12) }
            if index == lead && window?.firstResponder === self { area.stroke(theme[.cherry], radius: 12, width: 1.5) }
            let faint: CGFloat = place == carried ? 0.4 : 1
            icon(place).draw(in: NSRect(x: 8, y: area.midY - 8, width: 16, height: 16), alpha: faint)
            let ink = theme[isCurrent ? .ink : .panelInk]
            place.name.draw(in: NSRect(x: 32, y: area.minY, width: area.width - 40 - (kind == .bookmarks ? 20 : 0), height: area.height), Fonts.round(13), ink.withAlphaComponent(faint))
            if kind != .bookmarks { continue }
            let remove = removeArea(index), pointed = index == hovered && overRemove
            if pointed { remove.fill(theme[.cherry], radius: 9) }
            cross(remove.insetBy(dx: 5.5, dy: 5.5), pointed ? .white : ink.withAlphaComponent(index == hovered ? 1 : 0.5))
        }
        if let dropSlot {
            let y = min(max(CGFloat(dropSlot) * SideList.rowHeight - 2, 0), max(0, bounds.height - 4))
            NSRect(x: 4, y: y, width: bounds.width - 8, height: 4).fill(theme[.panelMark], radius: 2)
        }
    }

    // ---- ポインターとキー ----

    override var acceptsFirstResponder: Bool { true }

    override func mouseEntered(with event: NSEvent) { isPointed = true }

    override func mouseMoved(with event: NSEvent) {
        let at = point(event)
        hovered = index(at: at)
        overRemove = kind == .bookmarks && hovered.map { removeArea($0).contains(at) } == true
        toolTip = overRemove ? "ブックマークから外す (フォルダは消えない)" : hovered.map { places[$0].path }
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        (isPointed, hovered, overRemove) = (false, nil, false)
        needsDisplay = true
        if kind == .recent { browser.sidebar.showAll() }
    }

    override func mouseDown(with event: NSEvent) {
        let at = point(event)
        pressed = index(at: at)
        pressedAt = at
        pressedRemove = kind == .bookmarks && pressed.map { removeArea($0).contains(at) } == true
        // 外すと下の行がポインターの下へ上がってくる。ダブルクリックで 2 つ消さない
        if pressedRemove && event.clickCount > 1 { pressed = nil }
    }

    override func mouseDragged(with event: NSEvent) {
        guard kind == .bookmarks, !pressedRemove, let index = pressed, dragged(pressedAt, point(event)) else { return }
        pressed = nil
        let place = places[index]
        carried = place
        needsDisplay = true
        let data = NSPasteboardItem()
        data.setString(place.path, forType: DragContents.bookmarkType)
        let item = NSDraggingItem(pasteboardWriter: data)
        item.setDraggingFrame(NSRect(x: 8, y: area(index).midY - 8, width: 16, height: 16), contents: icon(place))
        beginDraggingSession(with: [item], event: event, source: self)
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        context == .withinApplication ? [.move, .generic, .copy, .link] : []
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
        carried = nil
        dropSlot = nil
        browser.endDrop()
    }

    override func mouseUp(with event: NSEvent) {
        guard let index = pressed, index == self.index(at: point(event)) else { return }
        pressed = nil
        let place = places[index]
        if !pressedRemove { browser.open(place.path) }
        else if removeArea(index).contains(point(event)) { browser.removeBookmark(place.path) }
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        index(at: point(event)).map { browser.placeMenu(places[$0], kind) }
    }

    override func keyDown(with event: NSEvent) {
        let now = lead ?? places.firstIndex { samePath($0.path, browser.current) }
        switch event.specialKey {
        case .upArrow?: moveLead(max((now ?? 0) - 1, 0))
        case .downArrow?: moveLead(min((now ?? -1) + 1, places.count - 1))
        case .carriageReturn?, .enter?: if let now { browser.open(places[now].path) }
        case .deleteForward?, .delete?, .backspace?:
            guard let now else { return }
            if kind == .bookmarks { browser.removeBookmark(places[now].path) }
            if kind == .recent { browser.removeRecent(places[now].path) }
        default: super.keyDown(with: event)
        }
    }

    private func moveLead(_ index: Int) {
        guard places.indices.contains(index) else { return }
        lead = index
        scrollToVisible(area(index))
        needsDisplay = true
    }

    // ---- 落とす。ブックマークの欄だけは、フォルダなら並びに加え、ファイルだけならその中へ入れる ----

    private func joins(_ info: NSDraggingInfo) -> Bool { kind == .bookmarks && !browser.contents(info).onlyFiles }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { draggingUpdated(sender) }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        let at = convert(sender.draggingLocation, from: nil)
        scrollNearEdge(at)
        if joins(sender) {
            browser.dropFrame.area = nil
            dropSlot = slot(at)
            let mask = sender.draggingSourceOperationMask
            return [.link, .generic, .copy, .move].first { mask.contains($0) } ?? []
        }
        let index = self.index(at: at)
        return browser.over(sender, index.map { places[$0].path }, mark: index.map(area), in: self, within: browser.sidebar, radius: 12)
    }

    private func slot(_ point: NSPoint) -> Int { min(max(Int((point.y / SideList.rowHeight).rounded()), 0), places.count) }

    // 欄の上端か下端へ寄せている間は、隠れている行を出す
    private func scrollNearEdge(_ at: NSPoint) {
        let view = visibleRect
        if at.y < view.minY + 12 { scrollToVisible(NSRect(x: 0, y: max(0, view.minY - 6), width: 1, height: 1)) }
        else if at.y > view.maxY - 12 { scrollToVisible(NSRect(x: 0, y: min(bounds.maxY - 1, view.maxY + 5), width: 1, height: 1)) }
    }

    override func draggingExited(_ sender: NSDraggingInfo?) {
        dropSlot = nil
        browser.dropFrame.area = nil
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let at = convert(sender.draggingLocation, from: nil)
        dropSlot = nil
        if !joins(sender) { return browser.drop(sender, into: index(at: at).map { places[$0].path }) }
        let held = browser.contents(sender), index = slot(at)
        browser.endDrop()
        if let moved = held.bookmark { browser.moveBookmark(moved, to: index) } else { browser.addBookmarks(held.folders, at: index) }
        return true
    }
}
