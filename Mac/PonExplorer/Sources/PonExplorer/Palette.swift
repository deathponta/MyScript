import AppKit

struct RGB: Equatable {
    var r: UInt8
    var g: UInt8
    var b: UInt8
    var alpha: UInt8 = 255

    init(_ r: UInt8, _ g: UInt8, _ b: UInt8, alpha: UInt8 = 255) {
        (self.r, self.g, self.b, self.alpha) = (r, g, b, alpha)
    }

    init(_ value: Int) {
        self.init(UInt8(value >> 16 & 0xFF), UInt8(value >> 8 & 0xFF), UInt8(value & 0xFF))
    }

    static let white = RGB(0xFFFFFF)
    static let black = RGB(0x000000)
    static let clear = RGB(255, 255, 255, alpha: 0)

    var color: NSColor {
        NSColor(srgbRed: CGFloat(r) / 255, green: CGFloat(g) / 255, blue: CGFloat(b) / 255, alpha: CGFloat(alpha) / 255)
    }

    func fade(_ alpha: UInt8) -> RGB { RGB(r, g, b, alpha: alpha) }
}

enum Shade {
    case soda, sodaShade, sodaPale, sodaDeep, ink, inkSoft, tint, onSoda, sodaEdge, tabHover, headerMark
    case ice, cherry, cherryPale, gaugeFill
    case boxBack, boxInk, boxInkSoft, boxEdge, boxArrow, boxHover, boxMark
    case panelBack, panelInk, panelInkSoft, panelHover, panelArrow, panelMark, panelPickEdge, panelEdge
    case listInk, listInkSoft, listHover, listSelected, listIdle, listEdge, listLine
}

// 1 つの窓で使う色
struct Theme {
    fileprivate(set) var colors: [Shade: RGB]

    func rgb(_ shade: Shade) -> RGB { colors[shade] ?? .black }
    subscript(_ shade: Shade) -> NSColor { rgb(shade).color }
}

// UI の色は、元の配色から色合いと鮮やかさだけをずらして作る。
// 見た目の明るさは元の色に揃えるので、どの色を選んでも文字の読みやすさは変わらない。
// カラーコードで決めた時だけは、背景をその色そのものにし、上に載る文字の色を背景に合わせて選ぶ
enum Palette {
    static let defaultHue = 156.0
    static let maxVividness = 1.8

    private static let shifted: [Shade] = [.soda, .sodaShade, .sodaPale, .sodaDeep, .ink, .inkSoft, .tint, .onSoda, .sodaEdge]

    private static let originals: [Shade: RGB] = [
        .soda: RGB(0xBFE9D8), .sodaShade: RGB(0x93D3BC), .sodaPale: RGB(0xE3F6EE), .sodaDeep: RGB(0x5DB99A),
        .ink: RGB(0x3F4B45), .inkSoft: RGB(0x5F7269), .tint: RGB(0xBFE9D8), .onSoda: RGB(0x3F4B45), .sodaEdge: RGB(0x5DB99A),
        .tabHover: RGB(255, 255, 255, alpha: 0x66), .panelEdge: .clear,
        .ice: .white, .cherry: RGB(0xD93A5B), .cherryPale: RGB(0xFFE1E6), .gaugeFill: RGB(0x26A0DA),
        .panelBack: .white, .panelMark: RGB(0xD93A5B), .panelPickEdge: .clear,
        .listInk: .black, .listInkSoft: RGB(0x6D6D6D), .listHover: RGB(0xE5F3FF), .listSelected: RGB(0xCCE8FF),
        .listIdle: RGB(0xD9D9D9), .listEdge: RGB(0x99D1FF), .listLine: RGB(0xE5E5E5),
    ]

    private static let cherry = RGB(0xD93A5B)
    private static let cherryPale = RGB(0xFFE1E6)

    static func theme(hue: Double, vividness: Double, exact: RGB?, panel: RGB?, box: RGB?) -> Theme {
        var colors = originals
        for shade in shifted { colors[shade] = shift(originals[shade]!, hue, vividness) }
        if let exact { fit(&colors, exact) }
        colors[.headerMark] = mark(colors[.sodaShade]!, colors[.onSoda]!)
        colors[.panelInk] = colors[.ink]
        colors[.panelInkSoft] = colors[.inkSoft]
        colors[.panelHover] = colors[.sodaPale]
        colors[.panelArrow] = colors[.sodaDeep]
        paintBox(&colors, box ?? .white)
        if let panel, panel != .white { paintPanel(&colors, panel) }
        return Theme(colors: colors)
    }

    private static func paintBox(_ colors: inout [Shade: RGB], _ back: RGB) {
        colors[.boxBack] = back
        colors[.boxInk] = colors[.ink]
        colors[.boxInkSoft] = colors[.inkSoft]
        colors[.boxEdge] = colors[.sodaDeep]
        colors[.boxArrow] = colors[.sodaDeep]
        colors[.boxHover] = colors[.tint]
        colors[.boxMark] = cherry
        if back == .white { return }

        let ink = readable(colors[.ink]!, back)
        colors[.boxInk] = ink
        if contrast(colors[.inkSoft]!, back) < readableContrast { colors[.boxInkSoft] = ink }
        if contrast(colors[.sodaDeep]!, back) < 1.5 { colors[.boxEdge] = ink.fade(0x80) }
        colors[.boxArrow] = colors[.boxInkSoft]
        colors[.boxHover] = hover(back, ink)
        if contrast(cherry, back) < 2.5 { colors[.boxMark] = ink } // 星は線が細いので、はっきり見える差が要る
    }

    // 白なら何も置き換えず、一覧は Windows 版と同じ色のまま
    private static func paintPanel(_ colors: inout [Shade: RGB], _ back: RGB) {
        let ink = readable(colors[.ink]!, back)
        let soft = contrast(colors[.inkSoft]!, back) >= readableContrast ? colors[.inkSoft]! : ink
        let list = readable(.black, back)
        let dark = list == .white
        let selected = apart(back, dark ? darkSelected : lightSelected)
        let idle = apart(back, dark ? darkIdle : lightIdle)
        var gray = dark ? RGB(0xC8C8C8) : RGB(0x6D6D6D)
        if contrast(gray, back) < readableContrast || contrast(gray, selected) < 3.5 || contrast(gray, idle) < 3.5 { gray = list }

        colors[.panelBack] = back
        colors[.panelInk] = ink
        colors[.panelInkSoft] = soft
        colors[.panelHover] = hover(back, ink)
        colors[.panelArrow] = soft
        colors[.panelMark] = mark(back, ink)
        colors[.panelPickEdge] = distance(back, cherryPale) < visible ? cherry : .clear
        colors[.panelEdge] = distance(back, colors[.soda]!) < visible ? ink.fade(0x40) : .clear
        colors[.listInk] = list
        colors[.listInkSoft] = gray
        colors[.listHover] = hover(back, list)
        colors[.listSelected] = selected
        colors[.listIdle] = idle
        colors[.listEdge] = dark ? RGB(0x66B2FF) : RGB(0x0078D7)
        colors[.listLine] = list.fade(0x33)
    }

    // タイトルバーの文字が白い方が読めるか
    static func wantsDarkTitle(_ back: RGB) -> Bool { readable(originals[.ink]!, back) == .white }

    private static let readableContrast = 4.5
    private static let visible = 40.0 // 隣り合う 2 つの色を見分けられる差

    // 選択中の行の色。前から順に、背景と見分けが付く物を使う
    private static let lightSelected = [RGB(0xCCE8FF), RGB(0x99D1FF), RGB(0x66B7FF)]
    private static let lightIdle = [RGB(0xD9D9D9), RGB(0xBDBDBD), RGB(0xA0A0A0)]
    private static let darkSelected = [RGB(0x0B5394), RGB(0x083A66), RGB(0x3D2C8D)]
    private static let darkIdle = [RGB(0x505050), RGB(0x2A2A2A), RGB(0x000000)]

    private static func apart(_ background: RGB, _ choices: [RGB]) -> RGB {
        choices.first { distance(background, $0) >= visible }
            ?? choices.max { distance(background, $0) < distance(background, $1) }!
    }

    private static func mark(_ background: RGB, _ text: RGB) -> RGB { contrast(cherry, background) < 1.5 ? text : cherry }

    // ポインターを載せた所に重ねる色。文字が読みにくくならない向きへずらす
    private static func hover(_ background: RGB, _ text: RGB) -> RGB {
        let light = luminance(background)
        if luminance(text) > 0.5 { return (light < 0.05 ? RGB.white : RGB.black).fade(0x33) }
        return light > 0.6 ? RGB.black.fade(0x14) : RGB.white.fade(0x40)
    }

    private static func readable(_ preferred: RGB, _ background: RGB) -> RGB {
        if contrast(preferred, background) >= readableContrast { return preferred }
        return contrast(.black, background) > contrast(.white, background) ? .black : .white
    }

    private static func distance(_ a: RGB, _ b: RGB) -> Double {
        let (r, g, blue) = (Double(a.r) - Double(b.r), Double(a.g) - Double(b.g), Double(a.b) - Double(b.b))
        return (r * r + g * g + blue * blue).squareRoot()
    }

    // 指定された色を背景に敷き、その上に載る物だけを見える色に直す。白い欄の中の色はそのまま
    private static func fit(_ colors: inout [Shade: RGB], _ background: RGB) {
        let light = luminance(background)
        var text = readable(colors[.ink]!, background)
        let (h, s) = hueAndSaturation(background)
        var shade = withLuminance(h, s, light < 0.02 ? light + 0.02 : light * 0.77)
        if contrast(text, shade) < readableContrast { shade = withLuminance(h, s, light + (1 - light) * 0.15) }
        if text != .black && text != .white && contrast(text, shade) < readableContrast { text = .black }

        colors[.soda] = background
        colors[.sodaShade] = shade
        colors[.onSoda] = text
        if contrast(colors[.sodaEdge]!, background) < 1.5 { colors[.sodaEdge] = text }
        colors[.tabHover] = hover(shade, text)
        if contrast(background, .white) < 1.15 { colors[.panelEdge] = colors[.tint] }
    }

    // 枠線などを背景に揃えるための、色合いと鮮やかさ
    static func nearest(_ color: RGB) -> (hue: Double, vividness: Double) {
        let original = originals[.soda]!
        let (hue, saturation) = hueAndSaturation(color)
        let (baseHue, baseSaturation) = hueAndSaturation(original)
        // 白や黒に近い色は、わずかな色の差でも彩度の計算値が跳ね上がる
        let vividness = min(saturation / baseSaturation, range(color) / range(original))
        return (wrap(hue - baseHue + defaultHue), min(vividness, maxVividness))
    }

    static func code(_ c: RGB) -> String { String(format: "#%02X%02X%02X", Int(c.r), Int(c.g), Int(c.b)) }

    // #RRGGBB と #RGB。# は無くてもよく、全角で打たれても読む
    static func parse(_ text: String?) -> RGB? {
        var digits = (text ?? "").precomposedStringWithCompatibilityMapping.trimmingCharacters(in: .whitespaces)
        if digits.hasPrefix("#") { digits.removeFirst() }
        if digits.count == 3 { digits = digits.map { "\($0)\($0)" }.joined() }
        guard digits.count == 6, digits.allSatisfy({ $0.isASCII && $0.isHexDigit }), let value = Int(digits, radix: 16) else { return nil }
        return RGB(value)
    }

    static func toHsv(_ c: RGB) -> (hue: Double, saturation: Double, brightness: Double) {
        let top = Double(max(c.r, c.g, c.b)) / 255
        return (hueAndSaturation(c).hue, top == 0 ? 0 : range(c) / top, top)
    }

    static func fromHsv(_ hue: Double, _ saturation: Double, _ brightness: Double) -> RGB {
        func channel(_ n: Double) -> UInt8 {
            let k = (n + hue / 60).truncatingRemainder(dividingBy: 6)
            return UInt8((255 * brightness * (1 - saturation * min(max(min(k, 4 - k), 0), 1))).rounded())
        }
        return RGB(channel(5), channel(3), channel(1))
    }

    private static func wrap(_ hue: Double) -> Double { (hue + 360).truncatingRemainder(dividingBy: 360) }

    private static func shift(_ original: RGB, _ hue: Double, _ vividness: Double) -> RGB {
        if hue == defaultHue && vividness == 1 { return original }
        let (h, s) = hueAndSaturation(original)
        return withLuminance(wrap(h + hue - defaultHue), min(1, s * vividness), luminance(original))
    }

    private static func withLuminance(_ h: Double, _ s: Double, _ target: Double) -> RGB {
        var low = 0.0, high = 1.0
        for _ in 0..<12 {
            let middle = (low + high) / 2
            if luminance(fromHsl(h, s, middle)) < target { low = middle } else { high = middle }
        }
        return fromHsl(h, s, high)
    }

    private static func range(_ c: RGB) -> Double { Double(max(c.r, c.g, c.b) - min(c.r, c.g, c.b)) / 255 }

    static func contrast(_ a: RGB, _ b: RGB) -> Double {
        let x = luminance(a), y = luminance(b)
        return (max(x, y) + 0.05) / (min(x, y) + 0.05)
    }

    private static func hueAndSaturation(_ c: RGB) -> (hue: Double, saturation: Double) {
        let r = Double(c.r) / 255, g = Double(c.g) / 255, b = Double(c.b) / 255
        let top = max(r, g, b), bottom = min(r, g, b)
        let range = top - bottom
        if range == 0 { return (0, 0) }
        let hue: Double
        if top == r { hue = (g - b) / range } else if top == g { hue = 2 + (b - r) / range } else { hue = 4 + (r - g) / range }
        return (wrap(hue * 60), range / (1 - abs(top + bottom - 1)))
    }

    private static func fromHsl(_ hue: Double, _ saturation: Double, _ lightness: Double) -> RGB {
        func channel(_ n: Double) -> UInt8 {
            let k = (n + hue / 30).truncatingRemainder(dividingBy: 12)
            let value = lightness - saturation * min(lightness, 1 - lightness) * max(-1, min(k - 3, 9 - k, 1))
            return UInt8(min(max((value * 255).rounded(), 0), 255))
        }
        return RGB(channel(0), channel(8), channel(4))
    }

    private static func luminance(_ c: RGB) -> Double {
        func linear(_ v: UInt8) -> Double {
            let value = Double(v) / 255
            return v <= 10 ? value / 12.92 : pow((value + 0.055) / 1.055, 2.4)
        }
        return 0.2126 * linear(c.r) + 0.7152 * linear(c.g) + 0.0722 * linear(c.b)
    }
}
