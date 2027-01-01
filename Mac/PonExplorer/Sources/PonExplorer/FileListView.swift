import AppKit

// 大きい順。⌘ + ホイールはこの順に動く
enum ViewMode: Int { case thumbnails, details, compact }

enum Column: CaseIterable {
    case name, location, modified, type, space, size

    var title: String {
        switch self {
        case .name: return "名前"
        case .location: return "場所"
        case .modified: return "更新日時"
        case .type: return "種類"
        case .space: return "空き容量"
        case .size: return "サイズ"
        }
    }

    var sort: SortColumn {
        switch self {
        case .name: return .name
        case .location: return .location
        case .modified: return .modified
        case .type: return .type
        case .space, .size: return .size
        }
    }
}

// 詳細、一覧、サムネイルの 3 つの形でファイルを並べる。見えている分だけを描くので、画面外のファイルは読まれない
final class FileListView: FlippedView, NSDraggingSource, NSTextFieldDelegate {
    static let rowHeight: CGFloat = 22
    private static let tile = NSSize(width: 136, height: 164)
    private static let card = NSSize(width: 130, height: 160)
    private static let compactWidth: CGFloat = 230

    unowned let browser: Browser

    private(set) var mode = ViewMode.details
    private(set) var rows: [Entry] = []
    private(set) var selection: Set<String> = []
    private(set) var columns: [Column] = [.name, .modified, .type, .size]
    private var widths: [Column: CGFloat] = [.location: 190, .modified: 130, .type: 170, .space: 300, .size: 90]

    private var lead: Int? // 矢印キーの起点
    private var anchor: String? // Shift で範囲を選ぶ時の起点
    private var hovered: Int?

    // 今の押し方
    private var pressedAt = NSPoint.zero
    private var pressed: Entry?
    private var firstClicked: String?
    private var collapseOnRelease = false
    private var toggleOnRelease = false
    private var nameClicked = false
    private var bandReady = false

    private struct Band {
        let start: NSPoint
        let before: Set<String>
        let flips: Bool
        let adds: Bool
        var pointer: NSPoint // 窓の座標。スクロールしても動かない
        var covered: [Int] = []
    }
    private var band: Band?
    private var bandTimer: Timer?

    private var renameTimer: Timer?
    private var renameSoon = ""
    private var renaming: Entry?
    private var renameField: NSTextField?

    private var typed = ""
    private var typedAt = Date.distantPast

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        setAccessibilityLabel("ファイル一覧")
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    override var acceptsFirstResponder: Bool { true }

    override func becomeFirstResponder() -> Bool {
        needsDisplay = true
        return super.becomeFirstResponder()
    }

    override func resignFirstResponder() -> Bool {
        needsDisplay = true
        return super.resignFirstResponder()
    }

    var selected: [Entry] { selection.isEmpty ? [] : rows.filter { selection.contains($0.fullPath) } }
    var isBanding: Bool { band != nil }
    var isRenaming: Bool { renameField != nil }

    // ---- 並び ----

    private var clip: NSSize { enclosingScrollView?.contentSize ?? bounds.size }

    private var perLine: Int {
        switch mode {
        case .details: return 1
        case .compact: return max(1, Int(clip.height / FileListView.rowHeight))
        case .thumbnails: return max(1, Int(clip.width / FileListView.tile.width))
        }
    }

    private var lineSize: CGFloat { mode == .details ? FileListView.rowHeight : mode == .compact ? FileListView.compactWidth : FileListView.tile.height }

    // 番号のコマが占める所。サムネイルの右端の余りは、各コマに分ける
    private func cell(_ index: Int) -> NSRect {
        let per = perLine
        let (line, place) = (CGFloat(index / per), CGFloat(index % per))
        switch mode {
        case .details:
            return NSRect(x: 0, y: line * FileListView.rowHeight, width: bounds.width, height: FileListView.rowHeight)
        case .compact:
            return NSRect(x: line * FileListView.compactWidth, y: place * FileListView.rowHeight, width: FileListView.compactWidth, height: FileListView.rowHeight)
        case .thumbnails:
            let width = clip.width / CGFloat(per)
            return NSRect(x: place * width, y: line * FileListView.tile.height, width: width, height: FileListView.tile.height)
        }
    }

    // 描いて、押せる所
    func frame(of index: Int) -> NSRect {
        let cell = self.cell(index)
        if mode != .thumbnails { return cell }
        let card = FileListView.card
        return NSRect(x: cell.midX - card.width / 2, y: cell.midY - card.height / 2, width: card.width, height: card.height)
    }

    private func indexes(in area: NSRect, gap: CGFloat = 0) -> [Int] {
        if rows.isEmpty { return [] }
        let (from, to) = mode == .compact ? (area.minX, area.maxX) : (area.minY, area.maxY)
        let per = perLine
        let first = max(0, Int(from / lineSize)) * per
        let last = min(rows.count, (max(0, Int(to / lineSize)) + 1) * per)
        if first >= last { return [] }
        // 幅や高さの無い囲みも、触れた物として数える
        let touched = NSRect(x: area.minX, y: area.minY, width: max(area.width, 0.5), height: max(area.height, 0.5))
        return (first..<last).filter { cell($0).insetBy(dx: gap, dy: gap).intersects(touched) }
    }

    func index(at point: NSPoint) -> Int? {
        indexes(in: NSRect(origin: point, size: .zero)).first { frame(of: $0).contains(point) }
    }

    func relayout() {
        let lines = CGFloat((rows.count + perLine - 1) / perLine)
        let size = mode == .compact
            ? NSSize(width: max(clip.width, lines * lineSize), height: clip.height)
            : NSSize(width: clip.width, height: max(clip.height, lines * lineSize))
        if size != frame.size { setFrameSize(size) }
        needsDisplay = true
    }

    // スクロールした量。一覧表示だけは横の量になる
    var offset: CGFloat {
        get { mode == .compact ? visibleRect.minX : visibleRect.minY }
        set {
            guard let scroll = enclosingScrollView else { return }
            let limit = max(0, mode == .compact ? frame.width - clip.width : frame.height - clip.height)
            let at = min(max(newValue, 0), limit)
            scroll.contentView.scroll(to: mode == .compact ? NSPoint(x: at, y: 0) : NSPoint(x: 0, y: at))
            scroll.reflectScrolledClipView(scroll.contentView)
        }
    }

    func reveal(_ index: Int) { scrollToVisible(cell(index)) }

    // offset が nil なら、選んだ行が見える所まで送る
    func show(_ next: [Entry], select: Set<String>, offset: CGFloat?) {
        let leadPath = lead.flatMap { rows.indices.contains($0) ? rows[$0].fullPath : nil }
        rows = next
        band?.covered = [] // 番号は前の並びの物
        selection = select.isEmpty ? [] : Set(next.lazy.map(\.fullPath).filter(select.contains))
        hovered = nil
        let chosen = selection.isEmpty ? nil : rows.firstIndex { selection.contains($0.fullPath) }
        lead = leadPath.flatMap { path in rows.firstIndex { $0.fullPath == path } } ?? chosen
        relayout()
        if let offset { self.offset = offset } else if let chosen { reveal(chosen) }
        browser.selectionChanged()
    }

    // settle で、見出しの有無に合わせた高さへ直してもらってから、選んだ行を見せる
    func setMode(_ next: ViewMode, settle: () -> Void) {
        let keep = rows.firstIndex { selection.contains($0.fullPath) } ?? indexes(in: visibleRect).first
        mode = next
        enclosingScrollView?.contentView.scroll(to: .zero)
        settle()
        relayout()
        if let keep { reveal(keep) }
    }

    func select(_ next: Set<String>) {
        if next == selection { return }
        selection = next
        needsDisplay = true
        browser.selectionChanged()
    }

    override func selectAll(_ sender: Any?) { select(Set(rows.map(\.fullPath))) }

    // メニューバーの「編集」から届く。キーは Browser が先に受ける
    @objc func copy(_ sender: Any?) { browser.copySelected() }
    @objc func cut(_ sender: Any?) { browser.cutSelected() }
    @objc func paste(_ sender: Any?) { browser.paste() }

    // 検索窓から一覧へ移る
    func focusRow() {
        window?.makeFirstResponder(self)
        if rows.isEmpty { return }
        let index = rows.firstIndex { selection.contains($0.fullPath) } ?? 0
        if selection.isEmpty { pick(index) }
        reveal(index)
    }

    private func pick(_ index: Int) {
        lead = index
        anchor = rows[index].fullPath
        select([rows[index].fullPath])
    }

    // ---- 列 ----

    func setColumns(_ next: [Column]) {
        columns = next
        needsDisplay = true
    }

    func columnFrames() -> [(column: Column, x: CGFloat, width: CGFloat)] {
        let others = columns.reduce(0) { $0 + ($1 == .name ? 0 : widths[$1] ?? 0) }
        var x: CGFloat = 0
        return columns.map { column in
            let width = column == .name ? max(160, clip.width - others - 8) : widths[column] ?? 100
            defer { x += width }
            return (column, x, width)
        }
    }

    // 境目を動かすと、右側の列の幅が変わり、名前の列が残りを埋める
    func resize(_ column: Column, to width: CGFloat) {
        widths[column] = min(max(width, 50), 600)
        needsDisplay = true
    }

    // ---- 描く ----

    private var isActive: Bool { window?.firstResponder === self && window?.isKeyWindow == true }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        let active = isActive
        let frames = mode == .details ? columnFrames() : []
        for index in indexes(in: dirtyRect) {
            let entry = rows[index]
            let body = frame(of: index)
            let isSelected = selection.contains(entry.fullPath)
            if isSelected {
                body.fill(theme[active || index == hovered ? .listSelected : .listIdle])
                if index == hovered { body.stroke(theme[.listEdge]) }
            } else if index == hovered {
                body.fill(theme[.listHover])
            }
            if active && index == lead && !isSelected { body.stroke(theme[.listInkSoft].withAlphaComponent(0.6)) }
            let alpha: CGFloat = entry.isHidden || CutFiles.has(entry.fullPath) ? 0.45 : 1
            switch mode {
            case .details: drawDetails(entry, body, frames, alpha, theme)
            case .compact: drawCompact(entry, body, alpha, theme)
            case .thumbnails: drawTile(entry, body, alpha, theme)
            }
        }
        if let band {
            let area = bandArea(band)
            NSColor(srgbRed: 0, green: 0.47, blue: 0.84, alpha: 0.25).setFill()
            NSBezierPath(rect: area).fill()
            area.stroke(NSColor(srgbRed: 0, green: 0.47, blue: 0.84, alpha: 1))
        }
    }

    private func drawDetails(_ entry: Entry, _ body: NSRect, _ frames: [(column: Column, x: CGFloat, width: CGFloat)], _ alpha: CGFloat, _ theme: Theme) {
        let soft = theme[.listInkSoft]
        for (column, x, width) in frames {
            let cell = NSRect(x: x + 6, y: body.minY, width: width - 12, height: body.height)
            switch column {
            case .name:
                Icons.icon(entry).draw(in: NSRect(x: cell.minX, y: cell.midY - 8, width: 16, height: 16), alpha: alpha)
                entry.name.draw(in: NSRect(x: cell.minX + 21, y: cell.minY, width: cell.width - 21, height: cell.height), Fonts.list, theme[.listInk])
            case .location: PathText.relative(entry.folder, to: browser.current).draw(in: cell, Fonts.list, soft)
            case .modified: entry.modifiedText.draw(in: cell, Fonts.list, soft)
            case .type: entry.typeText.draw(in: cell, Fonts.list, soft)
            case .size: entry.sizeText.draw(in: cell, Fonts.list, soft, .right)
            case .space:
                if entry.total > 0 {
                    SpaceGauge.draw(NSRect(x: cell.minX, y: cell.midY - 5, width: max(0, cell.width - 140), height: 10), used: entry.used, theme: theme)
                }
                entry.spaceText.draw(in: NSRect(x: cell.maxX - 136, y: cell.minY, width: 136, height: cell.height), Fonts.list, soft, .right)
            }
        }
    }

    private func drawCompact(_ entry: Entry, _ body: NSRect, _ alpha: CGFloat, _ theme: Theme) {
        Icons.icon(entry).draw(in: NSRect(x: body.minX + 4, y: body.midY - 8, width: 16, height: 16), alpha: alpha)
        entry.name.draw(in: compactName(entry, body), Fonts.list, theme[.listInk])
        if entry.total > 0 {
            SpaceGauge.draw(NSRect(x: body.maxX - 62, y: body.midY - 4, width: 56, height: 8), used: entry.used, theme: theme)
        }
    }

    private func compactName(_ entry: Entry, _ body: NSRect) -> NSRect {
        NSRect(x: body.minX + 25, y: body.minY, width: body.width - 31 - (entry.total > 0 ? 62 : 0), height: body.height)
    }

    private func drawTile(_ entry: Entry, _ body: NSRect, _ alpha: CGFloat, _ theme: Theme) {
        let isDrive = entry.total > 0
        let area = NSRect(x: body.midX - 56, y: body.minY + 5, width: 112, height: isDrive ? 88 : 112)
        if let picture = entry.isFolder ? nil : thumbnail(entry) {
            let size = NSSize(width: picture.width, height: picture.height)
            let fit = min(0.5, area.width / size.width, area.height / size.height) // 絵は 2 倍の細かさで作ってある
            let shown = NSSize(width: size.width * fit, height: size.height * fit)
            NSImage(cgImage: picture, size: shown)
                .draw(in: NSRect(x: area.midX - shown.width / 2, y: area.midY - shown.height / 2, width: shown.width, height: shown.height), alpha: alpha)
        } else {
            let side = min(96, area.height)
            Icons.icon(entry).draw(in: NSRect(x: area.midX - side / 2, y: area.midY - side / 2, width: side, height: side), alpha: alpha)
        }
        if isDrive {
            SpaceGauge.draw(NSRect(x: body.midX - 52, y: body.minY + 95, width: 104, height: 7), used: entry.used, theme: theme)
            entry.spaceText.draw(in: NSRect(x: body.minX + 2, y: body.minY + 103, width: body.width - 4, height: 15), .systemFont(ofSize: 10), theme[.listInkSoft], .center)
        }
        entry.name.draw(in: tileName(body), Fonts.list, theme[.listInk], .center, lines: 2)
    }

    private func tileName(_ body: NSRect) -> NSRect { NSRect(x: body.minX + 5, y: body.minY + 121, width: body.width - 10, height: 34) }

    private func thumbnail(_ entry: Entry) -> CGImage? {
        Thumbnails.shared.picture(entry, isWanted: { [weak self] in
            guard let self, mode == .thumbnails, window?.isVisible == true else { return false }
            return indexes(in: visibleRect).contains { self.rows[$0] === entry }
        }, done: { [weak self] in
            self?.needsDisplay = true
        }, stale: { [weak self] in
            self?.browser.noteChange(entry.fullPath)
        })
    }

    // ---- ポインター ----

    private enum Spot { case icon, name, rest }

    // 文字の欄は列の幅いっぱいにあるので、文字の載っている所だけを名前と見なす
    private func spot(_ index: Int, _ point: NSPoint) -> Spot {
        let entry = rows[index], body = frame(of: index)
        let width = entry.name.width(Fonts.list)
        switch mode {
        case .details:
            guard let column = columnFrames().first(where: { $0.column == .name }) else { return .rest }
            let x = point.x - column.x
            return x < 24 ? .icon : x >= 27 && x <= 27 + min(width, column.width - 33) ? .name : .rest
        case .compact:
            let area = compactName(entry, body)
            return point.x < area.minX - 3 ? .icon : point.x >= area.minX && point.x <= area.minX + min(width, area.width) ? .name : .rest
        case .thumbnails:
            let area = tileName(body)
            if point.y < area.minY { return abs(point.x - body.midX) <= 56 ? .icon : .rest }
            return abs(point.x - area.midX) <= min(width, area.width) / 2 ? .name : .rest
        }
    }

    override func mouseMoved(with event: NSEvent) { hover(index(at: point(event))) }
    override func mouseExited(with event: NSEvent) { hover(nil) }

    private func hover(_ index: Int?) {
        if index == hovered { return }
        hovered = index
        needsDisplay = true
        let entry = index.map { rows[$0] }
        toolTip = entry.map { $0.drive != nil ? $0.driveHint : $0.fullPath }
    }

    override func mouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        stopRenameTimer()
        let at = point(event)
        let hit = index(at: at)
        let entry = hit.map { rows[$0] }
        pressedAt = at
        pressed = entry
        (collapseOnRelease, toggleOnRelease, nameClicked, bandReady) = (false, false, false, false)

        if event.clickCount > 1 {
            // 1 回目と 2 回目の間に一覧が入れ替わったら、別の物を開いてしまう
            if event.clickCount == 2, let entry, firstClicked == entry.fullPath {
                pressed = nil
                browser.openClicked(entry, showInfo: event.modifierFlags.contains(.option))
            }
            return
        }
        firstClicked = entry?.fullPath

        let toggles = event.modifierFlags.contains(.command), extends = event.modifierFlags.contains(.shift)
        let plain = !toggles && !extends
        guard let hit, let entry else {
            bandReady = true
            bandStart(event, flips: toggles, adds: extends)
            if plain { select([]) }
            return
        }
        let isSelected = selection.contains(entry.fullPath)
        let spot = self.spot(hit, at)
        // まだ選んでいない行の、名前と絵以外の所からも囲める
        if !isSelected && spot == .rest {
            bandReady = true
            bandStart(event, flips: toggles, adds: extends)
        }
        nameClicked = isSelected && selection.count == 1 && plain && spot == .name && entry.drive == nil && browser.activeFor > 0.3
        // 選択済みの行をつかんで運ぶかもしれないので、選択を変えるのは離すまで待つ
        collapseOnRelease = isSelected && plain && selection.count > 1
        toggleOnRelease = isSelected && toggles
        lead = hit
        if collapseOnRelease || toggleOnRelease { return }
        if extends { extend(to: hit, keeping: toggles) }
        else if toggles {
            anchor = entry.fullPath
            select(selection.union([entry.fullPath]))
        } else { pick(hit) }
        needsDisplay = true
    }

    private func extend(to index: Int, keeping: Bool = false) {
        let start = anchor.flatMap { path in rows.firstIndex { $0.fullPath == path } } ?? index
        anchor = rows[start].fullPath
        let range = Set(rows[min(start, index)...max(start, index)].map(\.fullPath))
        select(keeping ? selection.union(range) : range)
    }

    private var readyBand: Band?

    private func bandStart(_ event: NSEvent, flips: Bool, adds: Bool) {
        readyBand = Band(start: point(event), before: selection, flips: flips, adds: adds, pointer: event.locationInWindow)
    }

    override func mouseDragged(with event: NSEvent) {
        if band != nil {
            band?.pointer = event.locationInWindow
            updateBand()
            return
        }
        guard dragged(pressedAt, point(event)) else { return }
        nameClicked = false
        if bandReady {
            bandReady = false
            pressed = nil
            band = readyBand
            band?.pointer = event.locationInWindow
            bandTimer = Timer.scheduledTimer(timeInterval: 0.04, target: self, selector: #selector(bandTick), userInfo: nil, repeats: true)
            pickBand()
            updateBand()
            return
        }
        guard let pressed, selection.contains(pressed.fullPath) else { return }
        self.pressed = nil
        (collapseOnRelease, toggleOnRelease) = (false, false)
        beginDrag(event)
    }

    override func mouseUp(with event: NSEvent) {
        if band != nil {
            endBand()
            return
        }
        if let pressed {
            if collapseOnRelease {
                anchor = pressed.fullPath
                select([pressed.fullPath])
            }
            if toggleOnRelease { select(selection.subtracting([pressed.fullPath])) }
            if nameClicked { rename(soon: pressed) }
        }
        (collapseOnRelease, toggleOnRelease, nameClicked, bandReady) = (false, false, false, false)
        pressed = nil
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        window?.makeFirstResponder(self)
        stopRenameTimer()
        guard let hit = index(at: point(event)) else {
            select([])
            return browser.folderMenu()
        }
        if !selection.contains(rows[hit].fullPath) { pick(hit) }
        return browser.itemMenu(pressed: rows[hit])
    }

    // ---- 囲んで選ぶ ----

    // 一覧の外へ出た分は、端で止める
    private func bandArea(_ band: Band) -> NSRect {
        let at = convert(band.pointer, from: nil), view = visibleRect
        let end = NSPoint(x: min(max(at.x, view.minX), view.maxX), y: min(max(at.y, view.minY), view.maxY))
        return NSRect(x: min(band.start.x, end.x), y: min(band.start.y, end.y), width: abs(band.start.x - end.x), height: abs(band.start.y - end.y))
    }

    private func updateBand() {
        needsDisplay = true
        guard let now = band else { return }
        let covered = indexes(in: bandArea(now), gap: mode == .thumbnails ? 8 : 0)
        if covered == now.covered { return }
        band?.covered = covered
        pickBand()
    }

    // ⌘ なら囲んだ物の選択を反転し、Shift なら足す
    private func pickBand() {
        guard let band else { return }
        let inside = Set(band.covered.map { rows[$0].fullPath })
        select(band.flips ? band.before.symmetricDifference(inside) : band.adds ? band.before.union(inside) : inside)
    }

    // 端の外まで引っ張られている間、離れているほど速く送る
    @objc private func bandTick() {
        guard let band else { return }
        let at = convert(band.pointer, from: nil), view = visibleRect
        let (place, low, high) = mode == .compact ? (at.x, view.minX, view.maxX) : (at.y, view.minY, view.maxY)
        let over = place < low ? place - low : place > high ? place - high : 0
        if over == 0 { return }
        offset += over / 2 + (over < 0 ? -8 : 8)
        updateBand()
    }

    private func endBand() {
        bandTimer?.invalidate()
        bandTimer = nil
        band = nil
        readyBand = nil
        needsDisplay = true
    }

    // 選び直す前に戻す
    func cancelBand() {
        guard let before = band?.before else { return }
        endBand()
        select(before)
    }

    // ---- 運ぶ ----

    private func beginDrag(_ event: NSEvent) {
        let visible = Set(indexes(in: visibleRect))
        let at = point(event)
        let items = rows.enumerated().filter { selection.contains($0.element.fullPath) }.map { index, entry in
            let item = NSDraggingItem(pasteboardWriter: NSURL(fileURLWithPath: entry.fullPath))
            let side: CGFloat = mode == .thumbnails ? 64 : 16
            let place = visible.contains(index) ? frame(of: index) : NSRect(origin: at, size: .zero)
            let corner = mode == .thumbnails ? NSPoint(x: place.midX - side / 2, y: place.minY + 20) : NSPoint(x: place.minX + 6, y: place.midY - side / 2)
            item.setDraggingFrame(NSRect(x: corner.x, y: corner.y, width: side, height: side), contents: Icons.icon(entry))
            return item
        }
        if !items.isEmpty { beginDraggingSession(with: items, event: event, source: self) }
    }

    // ドライブを丸ごとコピーさせない。ブックマークとタブには使える
    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        selected.contains { $0.drive != nil } ? .link : [.copy, .move, .link, .generic]
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) { browser.endDrop() }

    // ---- キー ----

    override func keyDown(with event: NSEvent) {
        let per = perLine, sideways = mode == .compact
        let page = per * max(1, Int((sideways ? clip.width : clip.height) / lineSize))
        switch event.specialKey {
        case .carriageReturn?, .enter?, .newline?: browser.openSelected()
        case .delete?, .backspace?: browser.goBack()
        case .upArrow?: move(sideways ? -1 : -per, event)
        case .downArrow?: move(sideways ? 1 : per, event)
        case .leftArrow?: if mode != .details { move(sideways ? -per : -1, event) }
        case .rightArrow?: if mode != .details { move(sideways ? per : 1, event) }
        case .pageUp?: move(-page, event)
        case .pageDown?: move(page, event)
        case .home?: move(-rows.count, event)
        case .end?: move(rows.count, event)
        default:
            if event.isPrimary || !typeAhead(event.characters ?? "") { super.keyDown(with: event) }
        }
    }

    private func move(_ step: Int, _ event: NSEvent) {
        if rows.isEmpty { return }
        let from = lead ?? rows.firstIndex { selection.contains($0.fullPath) }
        var to = from.map { min(max($0 + step, 0), rows.count - 1) } ?? 0
        // 一番上の段で ↑(一覧表示では左端の列で ←)を押しても、先頭へは飛ばさない
        if let from, step == -perLine, step != -1, from + step < 0 { to = from }
        if event.modifierFlags.contains(.shift) {
            if anchor == nil { anchor = rows[from ?? 0].fullPath }
            lead = to
            extend(to: to)
        } else if event.isPrimary { lead = to } else { pick(to) }
        reveal(to)
        needsDisplay = true
    }

    // 名前の先頭を打つと、その行へ移る
    private func typeAhead(_ text: String) -> Bool {
        guard let first = text.unicodeScalars.first, !CharacterSet.controlCharacters.contains(first), first.value < 0xF700 || first.value > 0xF8FF else { return false }
        let fresh = Date().timeIntervalSince(typedAt) > 1
        if fresh && text == " " { return false }
        typed = fresh ? text : typed + text
        typedAt = Date()
        // 同じ文字を続けて打った時は、その文字で始まる次の行へ進む
        let repeated = typed.allSatisfy { $0 == typed.first }
        let wanted = repeated ? String(typed.prefix(1)) : typed
        let start = (lead ?? -1) + (repeated ? 1 : 0)
        let order = rows.indices.map { ($0 + max(start, 0)) % rows.count }
        if let found = order.first(where: { rows[$0].name.range(of: wanted, options: [.anchored, .caseInsensitive]) != nil }) {
            pick(found)
            reveal(found)
        }
        return true
    }

    // ---- 名前の変更 ----

    // ダブルクリックの 1 回目かもしれないので、2 回目が来ないと分かるまで待つ
    private func rename(soon entry: Entry) {
        renameSoon = entry.fullPath
        renameTimer = Timer.scheduledTimer(timeInterval: NSEvent.doubleClickInterval + 0.05, target: self, selector: #selector(renameTick), userInfo: nil, repeats: false)
    }

    func stopRenameTimer() {
        renameTimer?.invalidate()
        renameTimer = nil
    }

    @objc private func renameTick() {
        renameTimer = nil
        if NSEvent.pressedMouseButtons != 0 || window?.firstResponder !== self { return }
        if let entry = selected.first, selection.count == 1, entry.fullPath == renameSoon { beginRename(entry) }
    }

    func beginRename(_ entry: Entry) {
        guard renameField == nil, let index = rows.firstIndex(where: { $0.fullPath == entry.fullPath }) else { return }
        reveal(index)
        let body = frame(of: index)
        var area: NSRect
        switch mode {
        case .details:
            guard let column = columnFrames().first(where: { $0.column == .name }) else { return }
            area = NSRect(x: column.x + 23, y: body.minY, width: max(170, column.width - 29), height: body.height)
        case .compact: area = NSRect(x: body.minX + 21, y: body.minY, width: body.width - 23, height: body.height)
        case .thumbnails: area = NSRect(x: body.minX - 20, y: body.minY + 119, width: body.width + 40, height: 22)
        }
        area.origin.x = max(0, area.minX)
        let field = NSTextField(frame: area)
        field.font = Fonts.list
        field.stringValue = entry.name
        field.textColor = browser.theme[.listInk]
        field.backgroundColor = browser.theme[.panelBack]
        field.focusRingType = .none
        field.isBezeled = false
        field.isBordered = true
        field.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.delegate = self
        field.setAccessibilityLabel("新しい名前")
        addSubview(field)
        renaming = entry
        renameField = field
        window?.makeFirstResponder(field)
        let stem = entry.isFolder ? entry.name : (entry.name as NSString).deletingPathExtension
        field.currentEditor()?.selectedRange = NSRange(location: 0, length: (stem as NSString).length)
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        if selector == #selector(NSResponder.cancelOperation(_:)) { renaming = nil }
        else if selector != #selector(NSResponder.insertNewline(_:)) { return false }
        window?.makeFirstResponder(self)
        return true
    }

    // Enter でも、外側のクリックでも決まる
    func controlTextDidEndEditing(_ notification: Notification) {
        guard let field = renameField else { return }
        let entry = renaming
        (renameField, renaming) = (nil, nil)
        let name = field.stringValue
        DispatchQueue.main.async { field.removeFromSuperview() }
        if let entry { browser.rename(entry, to: name) }
    }
}

// 一覧表示では、普通の縦のホイールでも横へ送る。⌘ か Ctrl を押しながらなら、表示を切り替える
final class FileScrollView: ThinScrollView {
    private var wheel = WheelSteps()

    override func scrollWheel(with event: NSEvent) {
        guard let list = documentView as? FileListView else { return super.scrollWheel(with: event) }
        if event.isPrimary {
            let steps = wheel.take(event)
            if steps != 0 { list.browser.turnView(steps) }
        } else if list.mode == .compact && abs(event.scrollingDeltaY) > abs(event.scrollingDeltaX) {
            list.offset -= event.hasPreciseScrollingDeltas ? event.scrollingDeltaY : (event.scrollingDeltaY > 0 ? 230 : -230)
        } else {
            super.scrollWheel(with: event)
        }
    }
}

// 詳細表示の見出し。押すと並べ替え、境目をつかむと幅が変わる
final class ListHeader: FlippedView {
    static let height: CGFloat = 24

    private let list: FileListView
    private var hovered: Column?
    private var resizing: (column: Column, right: CGFloat)?

    init(_ list: FileListView) {
        self.list = list
        super.init(frame: .zero)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    override func draw(_ dirtyRect: NSRect) {
        let theme = list.browser.theme
        for (column, x, width) in list.columnFrames() {
            let area = NSRect(x: x, y: 0, width: width, height: bounds.height)
            if column == hovered { area.fill(theme[.listHover]) }
            NSRect(x: area.maxX - 1, y: 4, width: 1, height: bounds.height - 8).fill(theme[.listLine])
            let arrow = column.sort == list.browser.order.column ? (list.browser.order.descending ? " ▼" : " ▲") : ""
            (column.title + arrow).draw(in: area.insetBy(dx: 6, dy: 0), Fonts.list, theme[.listInkSoft])
        }
    }

    private func edge(_ x: CGFloat) -> (column: Column, right: CGFloat)? {
        list.columnFrames().dropFirst().first { abs($0.x - x) < 4 }.map { ($0.column, $0.x + $0.width) }
    }

    override func mouseMoved(with event: NSEvent) {
        let x = point(event).x
        (edge(x) == nil ? NSCursor.arrow : NSCursor.resizeLeftRight).set()
        hovered = list.columnFrames().first { x >= $0.x && x < $0.x + $0.width }?.column
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        NSCursor.arrow.set()
        hovered = nil
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) { resizing = edge(point(event).x) }

    override func mouseDragged(with event: NSEvent) {
        guard let resizing else { return }
        list.resize(resizing.column, to: resizing.right - point(event).x)
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        defer { resizing = nil }
        let at = point(event)
        guard resizing == nil, bounds.contains(at) else { return }
        if let column = list.columnFrames().first(where: { at.x >= $0.x && at.x < $0.x + $0.width })?.column { list.browser.sort(by: column.sort) }
    }
}
