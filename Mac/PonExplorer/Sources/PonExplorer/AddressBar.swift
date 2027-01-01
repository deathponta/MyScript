import AppKit

// 今のフォルダまでの道のり。余白を押すとパスの文字列に変わる
final class AddressBar: FlippedView, NSDraggingSource, NSTextFieldDelegate {
    private struct Crumb {
        let name: String
        let path: String
        let x: CGFloat
        let width: CGFloat
    }

    unowned let browser: Browser
    private let field = NSTextField()
    private var crumbs: [Crumb] = []
    private var total: CGFloat = 0
    private var scrolled: CGFloat = 0
    private var hovered: Int?
    private var overStar = false
    private var pressed: Int?
    private var pressedStar = false
    private var pressedAt = NSPoint.zero
    private var carried = ""
    private var settled = "" // 開き終えたか、取り消した文字。欄を離れても開き直さない

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        field.isBordered = false
        field.drawsBackground = false
        field.focusRingType = .none
        field.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.font = Fonts.round(13)
        field.delegate = self
        field.isHidden = true
        field.setAccessibilityLabel("アドレス")
        addSubview(field)
        registerForDraggedTypes(DragContents.types)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    private var strip: NSRect { NSRect(x: 12, y: 0, width: max(0, bounds.width - 12 - 42), height: bounds.height) }
    private var star: NSRect { NSRect(x: bounds.width - 38, y: bounds.midY - 11, width: 22, height: 22) }

    func showFolder() {
        var x: CGFloat = 0
        crumbs = PathText.crumbs(browser.current).map { name, path in
            let width = name.width(Fonts.round(13)) + 16
            defer { x += width + 12 }
            return Crumb(name: name, path: path, x: x, width: width)
        }
        total = x
        hovered = nil
        pressed = nil
        scrolled = max(0, total - strip.width)
        endEdit()
        needsDisplay = true
    }

    override func layout() {
        super.layout()
        let height = Fonts.round(13).lineHeight + 4
        field.frame = NSRect(x: 14, y: bounds.midY - height / 2 + Fonts.round(13).sink, width: max(0, bounds.width - 14 - 44), height: height)
        scrolled = max(0, total - strip.width)
    }

    func paint() {
        field.textColor = browser.theme[.boxInk]
        needsDisplay = true
    }

    private func area(_ index: Int) -> NSRect {
        NSRect(x: strip.minX + crumbs[index].x - scrolled, y: 5, width: crumbs[index].width, height: bounds.height - 10)
    }

    private func index(at point: NSPoint) -> Int? {
        field.isHidden && strip.contains(point) ? crumbs.indices.first { area($0).contains(point) } : nil
    }

    func folder(at point: NSPoint) -> String? { index(at: point).map { crumbs[$0].path } }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.boxBack], radius: 19)
        bounds.stroke(theme[.boxEdge], radius: 19, width: 1.5)
        drawStar(theme)
        if !field.isHidden { return }
        NSGraphicsContext.saveGraphicsState()
        strip.clip()
        for (index, crumb) in crumbs.enumerated() {
            let area = self.area(index)
            if index == hovered { area.fill(theme[.boxHover], radius: 12) }
            crumb.name.draw(in: area.insetBy(dx: 8, dy: 0), Fonts.round(13), theme[.boxInk])
            let x = area.maxX + 4, y = area.midY
            line([(NSPoint(x: x, y: y - 4), NSPoint(x: x + 4, y: y)), (NSPoint(x: x + 4, y: y), NSPoint(x: x, y: y + 4))], theme[.boxArrow], 2)
        }
        NSGraphicsContext.restoreGraphicsState()
    }

    private func drawStar(_ theme: Theme) {
        let corners: [(CGFloat, CGFloat)] = [(10, 1), (12.8, 6.8), (19, 7.6), (14.4, 12), (15.6, 18.4), (10, 15.2), (4.4, 18.4), (5.6, 12), (1, 7.6), (7.2, 6.8)]
        let path = NSBezierPath()
        for (number, corner) in corners.enumerated() {
            let at = NSPoint(x: star.minX + 1 + corner.0, y: star.minY + 1 + corner.1)
            if number == 0 { path.move(to: at) } else { path.line(to: at) }
        }
        path.close()
        if overStar {
            var turn = AffineTransform(translationByX: star.midX, byY: star.midY)
            turn.rotate(byDegrees: -14)
            turn.translate(x: -star.midX, y: -star.midY)
            path.transform(using: turn)
        }
        if browser.isMarked {
            theme[.boxMark].setFill()
            path.fill()
        }
        path.lineWidth = 2
        path.lineJoinStyle = .round
        theme[.boxMark].setStroke()
        path.stroke()
    }

    // ---- ポインター ----

    override func mouseMoved(with event: NSEvent) {
        let at = point(event)
        hovered = index(at: at)
        overStar = star.insetBy(dx: -6, dy: -6).contains(at)
        toolTip = overStar ? (browser.isMarked ? "このフォルダをブックマークから外す" : "このフォルダをブックマークに追加") : nil
        (overStar ? NSCursor.arrow : hovered != nil ? NSCursor.pointingHand : NSCursor.iBeam).set()
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        (hovered, overStar) = (nil, false)
        NSCursor.arrow.set()
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        let at = point(event)
        pressedAt = at
        pressedStar = star.insetBy(dx: -6, dy: -6).contains(at)
        pressed = pressedStar ? nil : index(at: at)
        if !pressedStar && pressed == nil && field.isHidden { beginEdit() }
    }

    override func mouseDragged(with event: NSEvent) {
        guard let index = pressed, crumbs[index].path != PathText.computer, dragged(pressedAt, point(event)) else { return }
        pressed = nil
        carried = crumbs[index].path
        browser.beginCarry()
        let item = NSDraggingItem(pasteboardWriter: NSURL(fileURLWithPath: carried))
        item.setDraggingFrame(NSRect(x: area(index).minX, y: bounds.midY - 8, width: 16, height: 16), contents: Icons.folder)
        beginDraggingSession(with: [item], event: event, source: self)
    }

    override func mouseUp(with event: NSEvent) {
        let at = point(event)
        if pressedStar && star.insetBy(dx: -6, dy: -6).contains(at) { browser.toggleStar() }
        if let index = pressed, index == self.index(at: at) { browser.open(crumbs[index].path) }
        (pressed, pressedStar) = (nil, false)
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        PathText.isVolumeRoot(carried) ? .link : [.copy, .move, .link, .generic]
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) { browser.endCarry(carried) }

    override func menu(for event: NSEvent) -> NSMenu? {
        .manual([
            ActionItem("アドレスをコピー") { Clipboard.copyText(self.browser.current) },
            ActionItem("貼り付けて移動") {
                if let text = NSPasteboard.general.string(forType: .string), !text.isEmpty { self.browser.go(to: text) }
            },
            ActionItem("アドレスを編集") { self.beginEdit() },
        ])
    }

    // ---- 編集 ----

    var isEditing: Bool { !field.isHidden }

    func beginEdit() {
        settled = browser.current
        field.stringValue = settled
        field.isHidden = false
        window?.makeFirstResponder(field)
        field.currentEditor()?.selectAll(nil)
        needsDisplay = true
    }

    func endEdit() {
        if field.isHidden { return }
        settled = field.stringValue
        field.isHidden = true
        needsDisplay = true
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        if selector == #selector(NSResponder.insertNewline(_:)) {
            settled = field.stringValue
            browser.go(to: settled)
            return true
        }
        if selector == #selector(NSResponder.cancelOperation(_:)) {
            browser.showMessage(nil)
            settled = field.stringValue
            window?.makeFirstResponder(browser.list)
            return true
        }
        return false
    }

    // 打った後で他の場所を押しても移動する
    func controlTextDidEndEditing(_ notification: Notification) {
        if field.isHidden { return }
        let typed = field.stringValue == settled ? nil : field.stringValue
        endEdit()
        if let typed { browser.openTyped(typed) }
    }

    // ---- 落とす ----

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation { draggingUpdated(sender) }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        let at = convert(sender.draggingLocation, from: nil)
        // 長いパスでは上のフォルダが左へ隠れている。端へ寄せている間は出てくる
        if at.x < strip.minX + 24 { scrolled = max(0, scrolled - 8) }
        else if at.x > strip.maxX - 24 { scrolled = min(max(0, total - strip.width), scrolled + 8) }
        needsDisplay = true
        let index = self.index(at: at)
        return browser.over(sender, index.map { crumbs[$0].path }, mark: index.map(area), in: self, within: self, radius: 12)
    }

    override func draggingExited(_ sender: NSDraggingInfo?) { browser.dropFrame.area = nil }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        browser.drop(sender, into: folder(at: convert(sender.draggingLocation, from: nil)))
    }
}

// 検索窓と「サブフォルダも」
final class SearchBar: FlippedView, NSTextFieldDelegate {
    unowned let browser: Browser
    private let field = NSTextField()
    private let deepBox = NSButton(checkboxWithTitle: "サブフォルダも", target: nil, action: nil)
    private var overClear = false

    init(_ browser: Browser) {
        self.browser = browser
        super.init(frame: .zero)
        field.isBordered = false
        field.drawsBackground = false
        field.focusRingType = .none
        field.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.font = Fonts.round(13)
        field.delegate = self
        field.toolTip = "名前で探す (⌘F)"
        field.setAccessibilityLabel("検索")
        deepBox.target = self
        deepBox.action = #selector(deepChanged)
        deepBox.toolTip = "今のフォルダより下の、全部のフォルダから探す"
        deepBox.refusesFirstResponder = true
        addSubview(field)
        addSubview(deepBox)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    private var clear: NSRect { NSRect(x: deepBox.frame.minX - 24, y: bounds.midY - 9, width: 18, height: 18) }

    func show(text: String) {
        if field.stringValue != text { field.stringValue = text }
        deepBox.isEnabled = !browser.atComputer
        needsDisplay = true
    }

    func show(deep: Bool) { deepBox.state = deep ? .on : .off }

    func focus() {
        window?.makeFirstResponder(field)
        field.currentEditor()?.selectAll(nil)
    }

    func paint() {
        let theme = browser.theme
        field.textColor = theme[.boxInk]
        field.placeholderAttributedString = NSAttributedString(string: "検索", attributes: [.font: Fonts.round(13), .foregroundColor: theme[.boxInkSoft]])
        deepBox.attributedTitle = NSAttributedString(string: "サブフォルダも", attributes: [.font: Fonts.round(12), .foregroundColor: theme[.boxInk]])
        needsLayout = true
        needsDisplay = true
    }

    override func layout() {
        super.layout()
        deepBox.sizeToFit()
        deepBox.setFrameOrigin(NSPoint(x: bounds.width - deepBox.frame.width - 12, y: bounds.midY - deepBox.frame.height / 2))
        let height = Fonts.round(13).lineHeight + 4
        field.frame = NSRect(x: 34, y: bounds.midY - height / 2 + Fonts.round(13).sink, width: max(0, clear.minX - 38), height: height)
    }

    override func draw(_ dirtyRect: NSRect) {
        let theme = browser.theme
        bounds.fill(theme[.boxBack], radius: 19)
        bounds.stroke(theme[.boxEdge], radius: 19, width: 1.5)
        let glass = NSBezierPath(ovalIn: NSRect(x: 14, y: bounds.midY - 7, width: 10, height: 10))
        glass.lineWidth = 2.2
        theme[.boxInk].setStroke()
        glass.stroke()
        line([(NSPoint(x: 23, y: bounds.midY + 2), NSPoint(x: 27, y: bounds.midY + 6))], theme[.boxInk], 2.2)
        if field.stringValue.isEmpty { return }
        if overClear { clear.fill(theme[.cherry], radius: 9) }
        cross(clear.insetBy(dx: 5.5, dy: 5.5), overClear ? .white : theme[.boxInk])
    }

    override func mouseMoved(with event: NSEvent) {
        overClear = !field.stringValue.isEmpty && clear.contains(point(event))
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        overClear = false
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        if clear.contains(point(event)) { change("") }
        window?.makeFirstResponder(field)
    }

    private func change(_ text: String) {
        field.stringValue = text
        needsDisplay = true
        browser.searchChanged(text)
    }

    @objc private func deepChanged() { browser.setDeep(deepBox.state == .on) }

    func controlTextDidChange(_ notification: Notification) {
        needsDisplay = true
        browser.searchChanged(field.stringValue)
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        switch selector {
        case #selector(NSResponder.cancelOperation(_:)):
            change("")
            window?.makeFirstResponder(browser.list)
        case #selector(NSResponder.insertNewline(_:)), #selector(NSResponder.moveDown(_:)): browser.list.focusRow()
        default: return false
        }
        return true
    }
}
