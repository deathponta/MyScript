import Foundation

// 窓の位置と大きさ。macOS の座標なので、画面の左下から数える
struct WindowPlace: Codable, Equatable {
    var x: Int
    var y: Int
    var width: Int
    var height: Int

    enum CodingKeys: String, CodingKey { case x = "X", y = "Y", width = "Width", height = "Height" }
}

// ファイルの項目名は Windows 版と同じ
struct Settings: Equatable {
    var bookmarks: [String] = []
    var recent: [String] = [] // 最近アクセスしたフォルダ。新しい順
    var sidebarWidth = 230.0
    var width = 1100.0
    var height = 700.0
    var place: WindowPlace? // 無ければ画面の中央に width と height で出す
    var maximized = false
    var thumbnails = false
    var compact = false
    var drivesClosed = false
    var recentClosed = false
    var showHidden = false
    var hue = Palette.defaultHue
    var vividness = 1.0
    var color: String? // "#RRGGBB"。あれば色合いと鮮やかさより優先する
    var panelColor: String? // ブックマークとメイン。無ければ白
    var boxColor: String? // アドレスバー、検索、フィルタ、タイトルバー。無ければ白
    var tabs: [String] = []
    var activeTab = 0
}

extension Settings: Codable {
    enum CodingKeys: String, CodingKey {
        case bookmarks = "Bookmarks", recent = "Recent", sidebarWidth = "SidebarWidth", width = "Width", height = "Height", place = "Place"
        case maximized = "Maximized", thumbnails = "Thumbnails", compact = "Compact", drivesClosed = "DrivesClosed", recentClosed = "RecentClosed"
        case showHidden = "ShowHidden", hue = "Hue", vividness = "Vividness", color = "Color", panelColor = "PanelColor", boxColor = "BoxColor"
        case tabs = "Tabs", activeTab = "ActiveTab"
    }

    // 書かれていない項目は初期値のまま
    init(from decoder: Decoder) throws {
        self.init()
        let saved = try decoder.container(keyedBy: CodingKeys.self)
        func take<T: Decodable>(_ key: CodingKeys, _ value: inout T) throws {
            if let found = try saved.decodeIfPresent(T.self, forKey: key) { value = found }
        }
        try take(.bookmarks, &bookmarks)
        try take(.recent, &recent)
        try take(.sidebarWidth, &sidebarWidth)
        try take(.width, &width)
        try take(.height, &height)
        try take(.maximized, &maximized)
        try take(.thumbnails, &thumbnails)
        try take(.compact, &compact)
        try take(.drivesClosed, &drivesClosed)
        try take(.recentClosed, &recentClosed)
        try take(.showHidden, &showHidden)
        try take(.hue, &hue)
        try take(.vividness, &vividness)
        try take(.tabs, &tabs)
        try take(.activeTab, &activeTab)
        place = try saved.decodeIfPresent(WindowPlace.self, forKey: .place)
        color = try saved.decodeIfPresent(String.self, forKey: .color)
        panelColor = try saved.decodeIfPresent(String.self, forKey: .panelColor)
        boxColor = try saved.decodeIfPresent(String.self, forKey: .boxColor)
    }
}

struct PlainError: LocalizedError {
    let errorDescription: String?
    init(_ text: String) { errorDescription = text }
}

enum SettingsStore {
    private static let fileName = "local.settings"
    private static let gate = NSRecursiveLock()
    private static var chosen: String?

    // 規定の保存先は PonExplorer.app の隣。PONEXPLORER_DATA は検証用
    static let home: String = {
        if let folder = ProcessInfo.processInfo.environment["PONEXPLORER_DATA"], !folder.isEmpty {
            return URL(fileURLWithPath: folder).standardizedFileURL.path
        }
        let bundle = Bundle.main.bundleURL
        return (bundle.pathExtension == "app" ? bundle.deletingLastPathComponent() : bundle).standardizedFileURL.path
    }()

    // 選ばれた保存先を書いておくファイル。これだけは、いつもアプリの隣に要る。
    // 1 行目が今の保存先(空ならアプリの隣)、2 行目からは、キャッシュを引き取り終えていない前の保存先
    private static var pointerPath: String { PathText.join(home, "local.folder") }

    static var folder: String {
        locked {
            let found = chosen ?? readPointer().folder
            chosen = found
            return found
        }
    }

    // 選ばれた保存先が無い。外付けドライブを外した時など
    static var isMissing: Bool { !samePath(folder, home) && !directoryExists(folder) }

    private static var filePath: String { PathText.join(folder, fileName) }

    // 別に起動した PonExplorer が保存先を変えることもあるので、毎回確かめる
    static var stamp: Date {
        locked {
            chosen = readPointer().folder
            return Entry.stampOf(filePath)?.modified ?? .distantPast
        }
    }

    static func hasSettings(_ folder: String) -> Bool { itemExists(PathText.join(folder, fileName)) }

    // 保存先を変える。adopt なら、移った先にある設定を使う。キャッシュは後から ThumbnailCache が引き取る
    static func move(to next: String, adopt: Bool) throws {
        try locked {
            let files = FileManager.default
            var (old, waiting) = readPointer()
            if samePath(old, next) { return }
            let from = PathText.join(old, fileName), to = PathText.join(next, fileName)
            // 書けない場所なら、何も変えないうちにここで止まる
            let probe = to + ".tmp"
            try Data().write(to: URL(fileURLWithPath: probe))
            try files.removeItem(atPath: probe)
            let present = itemExists(to)
            let adopted = adopt && present
            let carry = !adopted && itemExists(from)
            let aside = !adopted && present
            waiting.removeAll { samePath($0, next) }
            waiting.append(old)
            if aside { try replace(to + ".old", with: to) }
            do {
                if carry { try files.copyItem(atPath: from, toPath: to) }
                try writePointer(next, waiting)
            } catch {
                // アプリの隣に書けない時など。移った先を元の姿に戻す
                if carry { try? files.removeItem(atPath: to) }
                if aside { try? replace(to, with: to + ".old") }
                throw error
            }
            chosen = next
            if carry { try? files.removeItem(atPath: from) } // 残っても、もう読まない
        }
    }

    static func waiting() -> [String] { locked { readPointer().waiting } }

    static func collected(_ old: String) {
        locked {
            let (now, waiting) = readPointer()
            let left = waiting.filter { !samePath($0, old) }
            if left.count < waiting.count { try? writePointer(now, left) }
        }
    }

    private static func readPointer() -> (folder: String, waiting: [String]) {
        guard itemExists(pointerPath) else { return (home, []) }
        guard let text = try? String(contentsOfFile: pointerPath, encoding: .utf8) else { return (chosen ?? home, []) }
        let lines = text.components(separatedBy: "\n")
        return (lines[0].hasPrefix("/") ? lines[0] : home, lines.dropFirst().filter { $0.hasPrefix("/") })
    }

    private static func writePointer(_ now: String, _ waiting: [String]) throws {
        if samePath(now, home) && waiting.isEmpty {
            if itemExists(pointerPath) { try FileManager.default.removeItem(atPath: pointerPath) }
            return
        }
        let lines = [samePath(now, home) ? "" : now] + waiting
        try Data(lines.joined(separator: "\n").utf8).write(to: URL(fileURLWithPath: pointerPath), options: .atomic)
    }

    static func load() -> Settings { locked { read() } }

    // 窓を複数開いても互いの変更を消さないよう、毎回読み直してから書く
    @discardableResult
    static func update(_ change: (inout Settings) -> Void) throws -> Settings {
        try locked {
            let before = read()
            var settings = before
            change(&settings)
            if settings == before { return settings }
            if isMissing { throw PlainError("保存先が見つからない: \(folder)") }
            try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
            try encoder.encode(settings).write(to: URL(fileURLWithPath: filePath), options: .atomic)
            return settings
        }
    }

    private static func read() -> Settings {
        _ = stamp // 保存先を読み直す
        guard let data = FileManager.default.contents(atPath: filePath) else { return Settings() }
        do {
            return try JSONDecoder().decode(Settings.self, from: data)
        } catch {
            // 壊れた設定は手で直せるように残す
            try? replace(filePath + ".broken", with: filePath)
            return Settings()
        }
    }

    private static func locked<T>(_ work: () throws -> T) rethrows -> T {
        gate.lock()
        defer { gate.unlock() }
        return try work()
    }

    // FileManager の移動は、同じ名前の物があると失敗する
    private static func replace(_ path: String, with source: String) throws {
        if rename(source, path) != 0 { throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno)) }
    }
}
