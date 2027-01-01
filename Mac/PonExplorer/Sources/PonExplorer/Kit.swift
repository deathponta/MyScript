import AppKit

enum Fonts {
    static func round(_ size: CGFloat, bold: Bool = false) -> NSFont {
        NSFont(name: bold ? "HiraginoSans-W6" : "HiraMaruProN-W4", size: size) ?? .systemFont(ofSize: size, weight: bold ? .bold : .medium)
    }
    static let list = NSFont.systemFont(ofSize: 12)
    static let small = NSFont.systemFont(ofSize: 11)
}

extension NSFont {
    var lineHeight: CGFloat { ceil(ascender - descender + leading) }
    // 行間は文字の下に付く。その半分だけ下げると、文字が縦の中央に来る
    var sink: CGFloat { leading / 2 }
}

extension String {
    func width(_ font: NSFont) -> CGFloat { ceil((self as NSString).size(withAttributes: [.font: font]).width) }

    // 1 行なら rect の縦の中央に、はみ出す分を「…」にして描く。lines が 2 以上なら上から折り返す。prose は文章で、行頭に「、」を置かない
    func draw(in rect: NSRect, _ font: NSFont, _ color: NSColor, _ alignment: NSTextAlignment = .left, lines: Int = 1, prose: Bool = false) {
        if rect.width <= 0 { return }
        let style = NSMutableParagraphStyle()
        style.alignment = alignment
        style.lineBreakMode = prose ? .byWordWrapping : lines > 1 ? .byCharWrapping : .byTruncatingTail
        let height = lines > 1 ? rect.height : font.lineHeight
        let area = NSRect(x: rect.minX, y: lines > 1 ? rect.minY : rect.midY - height / 2 + font.sink, width: rect.width, height: height)
        (self as NSString).draw(with: area, options: prose ? [.usesLineFragmentOrigin, .usesFontLeading] : [.usesLineFragmentOrigin, .truncatesLastVisibleLine],
                                attributes: [.font: font, .foregroundColor: color, .paragraphStyle: style], context: nil)
    }
}

extension NSRect {
    func fill(_ color: NSColor, radius: CGFloat = 0) {
        color.setFill()
        NSBezierPath(roundedRect: self, xRadius: radius, yRadius: radius).fill()
    }

    func stroke(_ color: NSColor, radius: CGFloat = 0, width: CGFloat = 1) {
        color.setStroke()
        let path = NSBezierPath(roundedRect: insetBy(dx: width / 2, dy: width / 2), xRadius: radius, yRadius: radius)
        path.lineWidth = width
        path.stroke()
    }
}

extension NSImage {
    func draw(in rect: NSRect, alpha: CGFloat) {
        draw(in: rect, from: .zero, operation: .sourceOver, fraction: alpha, respectFlipped: true, hints: nil)
    }
}

extension NSEvent {
    var isPrimary: Bool { !modifierFlags.intersection([.command, .control]).isEmpty }
}

// ドライブの使用量。色の付いた所が使用中、残りが空き。空きが 1 割を切ると赤くなる
enum SpaceGauge {
    static func draw(_ rect: NSRect, used: Double, theme: Theme) {
        let radius = rect.height / 2
        rect.fill(theme[.listLine], radius: radius)
        NSGraphicsContext.saveGraphicsState()
        NSBezierPath(roundedRect: rect, xRadius: radius, yRadius: radius).addClip()
        var filled = rect
        filled.size.width *= min(max(used, 0), 1)
        filled.fill(theme[1 - used < 0.1 ? .cherry : .gaugeFill])
        NSGraphicsContext.restoreGraphicsState()
    }
}

// 細かく刻むホイールやトラックパッドでは、1 目盛り分たまるまで待つ。奥へ回すと正
struct WheelSteps {
    private var turn: CGFloat = 0

    mutating func take(_ event: NSEvent) -> Int {
        let away = event.isDirectionInvertedFromDevice ? -event.scrollingDeltaY : event.scrollingDeltaY
        if away == 0 || !event.momentumPhase.isEmpty { return 0 }
        if !event.hasPreciseScrollingDeltas { return away > 0 ? 1 : -1 }
        turn = turn * away < 0 ? away : turn + away
        let steps = Int(turn / 40)
        turn -= CGFloat(steps) * 40
        return steps
    }
}

// 押すと action を呼ぶメニューの項目
final class ActionItem: NSMenuItem {
    private let run: () -> Void

    init(_ title: String, enabled: Bool = true, _ run: @escaping () -> Void) {
        self.run = run
        super.init(title: title, action: #selector(pick), keyEquivalent: "")
        target = self
        isEnabled = enabled
    }

    @available(*, unavailable)
    required init(coder: NSCoder) { fatalError("使わない") }

    @objc private func pick() { run() }
}

extension NSMenu {
    // 使えるかどうかを、項目ごとに自分で決めるメニュー
    static func manual(_ items: [NSMenuItem] = []) -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false
        items.forEach(menu.addItem)
        return menu
    }
}

final class ActionButton: NSButton {
    private var run: () -> Void = {}

    convenience init(_ title: String, _ run: @escaping () -> Void) {
        self.init(frame: .zero)
        self.title = title
        bezelStyle = .rounded
        font = Fonts.round(12)
        connect(run)
    }

    // 絵だけのボタン
    convenience init(symbol: String, _ tip: String, _ run: @escaping () -> Void) {
        self.init(frame: .zero)
        image = NSImage(systemSymbolName: symbol, accessibilityDescription: tip)?
            .withSymbolConfiguration(NSImage.SymbolConfiguration(pointSize: 15, weight: .semibold))
        imagePosition = .imageOnly
        isBordered = false
        toolTip = tip
        connect(run)
    }

    private func connect(_ run: @escaping () -> Void) {
        self.run = run
        target = self
        action = #selector(press)
        refusesFirstResponder = true
    }

    @objc private func press() { run() }
}

// 上から下へ数える座標の、ポインターの動きが届くビュー
class FlippedView: NSView {
    private var tracking: NSTrackingArea?

    override var isFlipped: Bool { true }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking { removeTrackingArea(tracking) }
        let area = NSTrackingArea(rect: .zero, options: [.mouseMoved, .mouseEnteredAndExited, .activeInActiveApp, .inVisibleRect], owner: self)
        addTrackingArea(area)
        tracking = area
    }

    func point(_ event: NSEvent) -> NSPoint { convert(event.locationInWindow, from: nil) }
}

// 細いバーのスクロール。太いバーだと、出たり消えたりするたびに並びの幅が変わる。macOS が環境に合わせて太い形へ戻すので、固定する
class ThinScrollView: NSScrollView {
    override var scrollerStyle: NSScroller.Style {
        get { .overlay }
        set { super.scrollerStyle = .overlay }
    }
}

// 下のビューへマウスを通す、落とす先を囲む枠
final class DropFrame: NSView {
    var area: NSRect? { didSet { needsDisplay = true } }
    var radius: CGFloat = 4

    override var isFlipped: Bool { true }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    override func draw(_ dirtyRect: NSRect) { area?.stroke(RGB(0xD93A5B).color, radius: radius, width: 2) }
}

// 今の窓の外へも効く、ドラッグと見なす動きの大きさ
func dragged(_ from: NSPoint, _ to: NSPoint) -> Bool { abs(from.x - to.x) > 4 || abs(from.y - to.y) > 4 }

// 画面を止めずにディスクを読む
func offMain<T>(_ work: @escaping @Sendable () -> T) async -> T {
    await withCheckedContinuation { waiting in
        DispatchQueue.global(qos: .userInitiated).async { waiting.resume(returning: work()) }
    }
}
