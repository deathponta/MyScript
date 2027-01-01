import AppKit

private enum ColorPlace: Int { case all, panel, box }

// 歯車のパネル。色、隠しファイル、保存先
final class SettingsPanel: NSViewController, NSPopoverDelegate, NSTextFieldDelegate {
    private static let size = NSSize(width: 410, height: 520)

    unowned let browser: Browser
    private let places = NSSegmentedControl(labels: ["全体・タブバー", "ブックマーク・メイン", "入力欄"], trackingMode: .selectOne, target: nil, action: nil)
    private let square = ColorSquare()
    private let slider = HueSlider()
    private let codeField = NSTextField()
    private let hint = NSTextField(labelWithString: "# と 6 桁の 0〜9、A〜F で入力。例: #BFE9D8")
    private lazy var resetColor = ActionButton("この場所を元に戻す") { [unowned self] in resetPlace() }
    private let hiddenBox = NSButton(checkboxWithTitle: "隠しファイルを表示", target: nil, action: nil)
    private let storage = NSTextField(labelWithString: "")
    private lazy var choose = ActionButton("フォルダを選ぶ") { [unowned self] in chooseStorage() }
    private lazy var resetStorage = ActionButton("アプリの隣に戻す") { [unowned self] in
        browser.root.closeSettings()
        askAndMove(SettingsStore.home)
    }
    private lazy var info = ActionButton("info") { [unowned self] in showInfo() }

    private var place: ColorPlace { ColorPlace(rawValue: places.selectedSegment) ?? .all }

    init(_ browser: Browser) {
        self.browser = browser
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("使わない") }

    override func loadView() {
        let view = FlippedView(frame: NSRect(origin: .zero, size: SettingsPanel.size))
        preferredContentSize = SettingsPanel.size
        let width = SettingsPanel.size.width - 36

        func label(_ text: String, _ y: CGFloat) {
            let label = NSTextField(labelWithString: text)
            label.font = Fonts.round(13, bold: true)
            label.frame = NSRect(x: 18, y: y, width: width, height: 20)
            view.addSubview(label)
        }

        label("UI の色", 14)
        places.selectedSegment = 0
        places.target = self
        places.action = #selector(placeChanged)
        places.frame = NSRect(x: 18, y: 40, width: width, height: 26)
        places.setToolTip("ツールバーと枠の色。タブバーは、それより少し濃い色になる", forSegment: 0)
        places.setToolTip("左の欄とファイル一覧の背景の色", forSegment: 1)
        places.setToolTip("アドレスバー、検索、フィルタと、一番上のタイトルバーの色", forSegment: 2)
        square.frame = NSRect(x: 18, y: 76, width: width, height: 190)
        square.picked = { [unowned self] in pick(pointed) }
        slider.frame = NSRect(x: 18, y: 278, width: width, height: 24)
        slider.picked = { [unowned self] in
            square.hue = slider.hue
            pick(pointed)
        }
        let codeLabel = NSTextField(labelWithString: "カラーコード")
        codeLabel.font = Fonts.round(13)
        codeLabel.frame = NSRect(x: 18, y: 316, width: 92, height: 20)
        codeField.frame = NSRect(x: 112, y: 313, width: 130, height: 24)
        codeField.delegate = self
        codeField.toolTip = "背景の色。#BFE9D8 の形で打つ"
        hint.font = .systemFont(ofSize: 11)
        hint.textColor = RGB(0xD93A5B).color
        hint.isHidden = true
        hint.frame = NSRect(x: 18, y: 340, width: width, height: 16)
        resetColor.frame = NSRect(x: 252, y: 311, width: 140, height: 28)
        hiddenBox.target = self
        hiddenBox.action = #selector(hiddenChanged)
        hiddenBox.toolTip = "隠しフォルダも出す。絵は薄くなる"
        hiddenBox.frame = NSRect(x: 18, y: 374, width: width, height: 22)
        label("設定とキャッシュの保存先", 416)
        storage.font = .systemFont(ofSize: 12)
        storage.lineBreakMode = .byTruncatingMiddle
        storage.frame = NSRect(x: 18, y: 440, width: width, height: 18)
        choose.frame = NSRect(x: 14, y: 468, width: 130, height: 30)
        resetStorage.frame = NSRect(x: 146, y: 468, width: 150, height: 30)
        info.frame = NSRect(x: 298, y: 468, width: 90, height: 30)
        info.toolTip = "バージョンを表示"
        for y in [364, 404] as [CGFloat] {
            let line = NSBox(frame: NSRect(x: 18, y: y, width: width, height: 1))
            line.boxType = .separator
            view.addSubview(line)
        }
        for part in [places, square, slider, codeLabel, codeField, hint, resetColor, hiddenBox, storage, choose, resetStorage, info] as [NSView] { view.addSubview(part) }
        self.view = view
    }

    // 開く前に呼ぶ
    func prepare() {
        loadViewIfNeeded()
        hiddenBox.state = browser.showHidden ? .on : .off
        storage.stringValue = SettingsStore.folder
        storage.toolTip = SettingsStore.folder
        resetStorage.isEnabled = !samePath(SettingsStore.folder, SettingsStore.home)
        showPicker()
        showCode()
    }

    func popoverDidClose(_ notification: Notification) {
        commitCode()
        browser.saveColors()
        browser.window.makeFirstResponder(browser.list)
    }

    // ---- 色 ----

    private var now: RGB {
        switch place {
        case .all: return browser.theme.rgb(.soda)
        case .panel: return browser.panelColor ?? .white
        case .box: return browser.boxColor ?? .white
        }
    }

    private var isStandard: Bool {
        switch place {
        case .all: return browser.exactColor == nil && browser.hue == Palette.defaultHue && browser.vividness == 1
        case .panel: return browser.panelColor == nil
        case .box: return browser.boxColor == nil
        }
    }

    private var pointed: RGB { Palette.fromHsv(slider.hue, square.saturation, square.brightness) }

    private func showPicker() {
        // 白や黒には色相が無い。つまみが勝手に動かないよう、同じ色を指している間は触らない
        if pointed != now {
            let hsv = Palette.toHsv(now)
            if hsv.saturation > 0 { slider.hue = hsv.hue }
            (square.saturation, square.brightness) = (hsv.saturation, hsv.brightness)
        }
        square.hue = slider.hue
        resetColor.isEnabled = !isStandard
        if Palette.parse(codeField.stringValue) != now { showCode() } // 打っている途中の文字は書き換えない
    }

    private func showCode() {
        codeField.stringValue = Palette.code(now)
        hint.isHidden = true
    }

    private func pick(_ color: RGB) {
        if color == now { return }
        browser.colorChanged = true
        switch place {
        case .all:
            browser.exactColor = color
            (browser.hue, browser.vividness) = Palette.nearest(color)
        case .panel: browser.panelColor = color
        case .box: browser.boxColor = color
        }
        browser.showColors()
        showPicker()
    }

    private func resetPlace() {
        switch place {
        case .all: (browser.hue, browser.vividness, browser.exactColor) = (Palette.defaultHue, 1, nil)
        case .panel: browser.panelColor = nil
        case .box: browser.boxColor = nil
        }
        browser.colorChanged = true
        browser.showColors()
        showPicker()
    }

    @objc private func placeChanged() {
        showPicker()
        showCode()
    }

    // 6 桁そろった時点で映す。3 桁は 6 桁の途中かもしれないので、Enter か欄を離れるまで待つ
    func controlTextDidChange(_ notification: Notification) {
        hint.isHidden = true
        if codeField.stringValue.trimmingCharacters(in: .whitespaces).count >= 6, let color = Palette.parse(codeField.stringValue) { pick(color) }
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        guard selector == #selector(NSResponder.insertNewline(_:)) else { return false }
        if Palette.parse(codeField.stringValue) == nil { hint.isHidden = false } else {
            commitCode()
            textView.selectAll(nil)
        }
        return true
    }

    func controlTextDidEndEditing(_ notification: Notification) { commitCode() }

    // 読めない文字は捨てて、今の色に戻す
    private func commitCode() {
        if let color = Palette.parse(codeField.stringValue) { pick(color) }
        showCode()
    }

    // ---- 隠しファイルと保存先 ----

    @objc private func hiddenChanged() { browser.setShowHidden(hiddenBox.state == .on) }

    private func chooseStorage() {
        browser.root.closeSettings()
        let dialog = NSOpenPanel()
        dialog.message = "設定とキャッシュの保存先"
        dialog.prompt = "ここに保存"
        dialog.canChooseDirectories = true
        dialog.canChooseFiles = false
        dialog.canCreateDirectories = true
        dialog.directoryURL = URL(fileURLWithPath: SettingsStore.folder)
        if dialog.runModal() == .OK, let folder = dialog.url { askAndMove(folder.path) }
    }

    private func askAndMove(_ next: String) {
        browser.saveColors() // パネルで変えた色を、移る前の設定に入れておく
        if samePath(next, SettingsStore.folder) { return }
        var adopt = false
        if SettingsStore.hasSettings(next) {
            let alert = NSAlert()
            alert.messageText = "このフォルダには、前に使っていた設定がある"
            alert.informativeText = "\(next)\n\n置き換えると、前の設定は local.settings.old として残る。"
            alert.addButton(withTitle: "前の設定を使う")
            alert.addButton(withTitle: "今の設定に置き換える")
            alert.addButton(withTitle: "やめる").keyEquivalent = "\u{1B}"
            let answer = alert.runModal()
            if answer == .alertThirdButtonReturn { return }
            adopt = answer == .alertFirstButtonReturn
        }
        browser.moveStorage(to: next, adopt: adopt)
    }

    private func showInfo() {
        browser.root.closeSettings()
        let scroll = NSTextView.scrollableTextView()
        scroll.frame = NSRect(x: 0, y: 0, width: 440, height: 200)
        if let text = scroll.documentView as? NSTextView {
            text.string = AppVersion.history
            text.font = .systemFont(ofSize: 13)
            text.isEditable = false
        }
        let alert = NSAlert()
        alert.messageText = "PonExplorer v\(AppVersion.text)"
        alert.accessoryView = scroll
        alert.addButton(withTitle: "閉じる")
        alert.runModal()
    }
}

// 右ほど鮮やか、下ほど暗い四角
private final class ColorSquare: FlippedView {
    var hue = 0.0 { didSet { needsDisplay = true } }
    var saturation = 0.0 { didSet { needsDisplay = true } }
    var brightness = 1.0 { didSet { needsDisplay = true } }
    var picked: () -> Void = {}

    override var acceptsFirstResponder: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        NSGraphicsContext.saveGraphicsState()
        NSBezierPath(roundedRect: bounds, xRadius: 10, yRadius: 10).addClip()
        // 中の位置は上から数えるので、90 度は下向き
        NSGradient(starting: .white, ending: Palette.fromHsv(hue, 1, 1).color)?.draw(in: bounds, angle: 0)
        NSGradient(starting: RGB.black.fade(0).color, ending: .black)?.draw(in: bounds, angle: 90)
        NSGraphicsContext.restoreGraphicsState()
        knob(NSPoint(x: bounds.width * saturation, y: bounds.height * (1 - brightness)))
    }

    private func take(_ event: NSEvent) {
        let at = point(event)
        move(to: at.x / bounds.width, 1 - at.y / bounds.height)
    }

    private func move(to saturation: Double, _ brightness: Double) {
        self.saturation = min(max(saturation, 0), 1)
        self.brightness = min(max(brightness, 0), 1)
        picked()
    }

    override func mouseDown(with event: NSEvent) {
        window?.makeFirstResponder(self)
        take(event)
    }

    override func mouseDragged(with event: NSEvent) { take(event) }

    override func keyDown(with event: NSEvent) {
        let step = 0.02
        switch event.specialKey {
        case .leftArrow?: move(to: saturation - step, brightness)
        case .rightArrow?: move(to: saturation + step, brightness)
        case .upArrow?: move(to: saturation, brightness + step)
        case .downArrow?: move(to: saturation, brightness - step)
        default: super.keyDown(with: event)
        }
    }
}

// 虹色の帯の上を動くつまみ
private final class HueSlider: FlippedView {
    var hue = 0.0 { didSet { needsDisplay = true } }
    var picked: () -> Void = {}

    override func draw(_ dirtyRect: NSRect) {
        let band = bounds.insetBy(dx: 0, dy: 5)
        NSGradient(colors: (0...6).map { Palette.fromHsv(Double($0) * 60, 1, 1).color })?
            .draw(in: NSBezierPath(roundedRect: band, xRadius: band.height / 2, yRadius: band.height / 2), angle: 0)
        knob(NSPoint(x: 9 + (bounds.width - 18) * hue / 360, y: bounds.midY))
    }

    private func take(_ event: NSEvent) {
        hue = min(max((point(event).x - 9) / (bounds.width - 18), 0), 1) * 360
        picked()
    }

    override func mouseDown(with event: NSEvent) { take(event) }
    override func mouseDragged(with event: NSEvent) { take(event) }
}

private func knob(_ at: NSPoint) {
    let circle = NSRect(x: at.x - 8, y: at.y - 8, width: 16, height: 16)
    circle.stroke(.black.withAlphaComponent(0.5), radius: 8, width: 4)
    circle.insetBy(dx: 1, dy: 1).stroke(.white, radius: 7, width: 2)
}
