import AppKit
import CryptoKit
import ImageIO
import QuickLookThumbnailing
import UniformTypeIdentifiers

struct ThumbnailKey: Hashable {
    let path: String
    let modified: Date
    let size: Int64

    init(_ entry: Entry) { (path, modified, size) = (entry.fullPath, entry.modified, entry.size) }

    var stamp: FileStamp { FileStamp(modified: modified, size: size) }
}

// 1 枚ずつ順番に絵を取る。一度作った絵は local.cache から出し、元のファイルを読み直さない
@MainActor
final class Thumbnails {
    static let shared = Thumbnails()

    private struct Request {
        let key: ThumbnailKey
        let old: ThumbnailKey? // 同じファイルの変更前の絵
        let isWanted: () -> Bool
        let done: () -> Void
        let stale: () -> Void
    }

    private enum Made {
        case picture(CGImage)
        case none
        case stale // 作る前か作っている間にファイルが変わった
    }

    private static let keepCount = 400
    private static let worker = DispatchQueue(label: "PonExplorer.Thumbnails", qos: .utility)

    private var kept: [ThumbnailKey: CGImage?] = [:] // 値の nil は「絵が無い」と分かったファイル
    private var keptOrder: [ThumbnailKey] = []
    private var newest: [String: ThumbnailKey] = [:]
    private var waiting: [Request] = []
    private var asked: Set<ThumbnailKey> = []
    private var busy = false

    // 手元の絵を返す。無いか古ければ、できた時に done を呼ぶ。描く時になって isWanted が false なら作らない。
    // entry を読んだ後でファイルが変わっていたら、絵は捨てて stale を呼ぶ
    func picture(_ entry: Entry, isWanted: @escaping () -> Bool, done: @escaping () -> Void, stale: @escaping () -> Void) -> CGImage? {
        let key = ThumbnailKey(entry)
        if let known = kept[key] { return known }
        let old = newest[key.path]
        if asked.insert(key).inserted {
            waiting.append(Request(key: key, old: old, isWanted: isWanted, done: done, stale: stale))
            work()
        }
        return old.flatMap { kept[$0] ?? nil }
    }

    private func work() {
        while !busy, !waiting.isEmpty {
            let request = waiting.removeFirst()
            guard request.isWanted() else {
                asked.remove(request.key)
                continue
            }
            busy = true
            Thumbnails.worker.async {
                let made = Thumbnails.make(request.key)
                if case .stale = made {} else if let old = request.old { ThumbnailCache.drop(old) }
                DispatchQueue.main.async { self.finish(request, made) }
            }
        }
    }

    private func finish(_ request: Request, _ made: Made) {
        busy = false
        asked.remove(request.key)
        switch made {
        case .picture(let image): keep(request.key, image)
        case .none: keep(request.key, nil)
        case .stale: break
        }
        if case .stale = made { request.stale() } else { request.done() }
        work()
    }

    private func keep(_ key: ThumbnailKey, _ image: CGImage?) {
        if let old = newest[key.path], old != key { kept.removeValue(forKey: old) }
        newest[key.path] = key
        kept.updateValue(image, forKey: key)
        keptOrder.append(key)
        if keptOrder.count <= Thumbnails.keepCount { return }
        let dropped = keptOrder.removeFirst()
        if keptOrder.contains(dropped) { return }
        kept.removeValue(forKey: dropped)
        if newest[dropped.path] == dropped { newest.removeValue(forKey: dropped.path) }
    }

    private nonisolated static func make(_ key: ThumbnailKey) -> Made {
        guard let before = Entry.stampOf(key.path) else { return .none } // 消えたファイル
        if before != key.stamp { return .stale }
        if let saved = ThumbnailCache.load(key) { return .picture(saved) }
        let image = extract(key.path)
        if let after = Entry.stampOf(key.path), after != before { return .stale }
        guard let image else { return .none }
        ThumbnailCache.save(key, image)
        return .picture(image)
    }

    private nonisolated static func extract(_ path: String) -> CGImage? {
        // 文字だけのファイルは白い紙になり、白い一覧では見えない。Windows 版と同じく種類の絵を出す
        if let type = UTType(filenameExtension: (path as NSString).pathExtension), type.conforms(to: .text), !type.conforms(to: .image) { return nil }

        // クラウドにしか無いファイルは、絵のためだけにダウンロードさせない
        let dataless: UInt32 = 0x4000_0000
        var info = stat()
        if lstat(path, &info) != 0 || info.st_flags & dataless != 0 { return nil }

        let request = QLThumbnailGenerator.Request(fileAt: URL(fileURLWithPath: path), size: CGSize(width: 112, height: 112),
                                                   scale: 2, representationTypes: .thumbnail)
        let finished = DispatchSemaphore(value: 0)
        var image: CGImage?
        QLThumbnailGenerator.shared.generateBestRepresentation(for: request) { found, _ in
            image = found?.cgImage
            finished.signal()
        }
        if finished.wait(timeout: .now() + 30) == .timedOut {
            QLThumbnailGenerator.shared.cancel(request)
            finished.wait()
        }
        return image
    }
}

// 設定と同じ保存先の local.cache に絵を HEIC で置く。名前は元ファイルのパス・サイズ・更新日時から決まるので、元が変われば別の名前になる
enum ThumbnailCache {
    private static let quality = 0.7
    private static let keepFiles = 3000
    private static let dropAtOnce = 300 // 上限に着くたびにフォルダを調べ直さなくて済むよう、まとめて消す
    private static let suffix = ".heic"

    private static let gate = NSRecursiveLock()
    private static var count = -1

    private static func folder(in place: String) -> String { PathText.join(place, "local.cache") }
    private static var folder: String { folder(in: SettingsStore.folder) }

    private static func file(_ key: ThumbnailKey) -> String {
        let text = "\(key.path)|\(key.size)|\(key.modified.timeIntervalSinceReferenceDate)"
        let digest = SHA256.hash(data: Data(text.utf8)).map { String(format: "%02X", $0) }.joined()
        return PathText.join(folder, digest + suffix)
    }

    private static func pictures(_ folder: String) -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: folder)) ?? []).filter { $0.hasSuffix(suffix) }
    }

    static func load(_ key: ThumbnailKey) -> CGImage? {
        guard let data = FileManager.default.contents(atPath: file(key)),
              let source = CGImageSourceCreateWithData(data as CFData, nil) else { return nil }
        return CGImageSourceCreateImageAtIndex(source, 0, nil)
    }

    // 保存できなくても表示はできる
    static func save(_ key: ThumbnailKey, _ image: CGImage) {
        gate.lock()
        defer { gate.unlock() }
        // 保存先を開いている時に絵を足すと、足した絵の絵を作り続ける
        if PathText.within(key.path, folder) || SettingsStore.isMissing { return }
        let data = NSMutableData()
        guard let output = CGImageDestinationCreateWithData(data, UTType.heic.identifier as CFString, 1, nil) else { return }
        CGImageDestinationAddImage(output, image, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
        guard CGImageDestinationFinalize(output) else { return }
        if count < 0 { count = pictures(folder).count }
        if count >= keepFiles { dropOldest() }
        try? FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        if data.write(toFile: file(key), atomically: true) { count += 1 }
    }

    static func drop(_ key: ThumbnailKey) {
        gate.lock()
        defer { gate.unlock() }
        if (try? FileManager.default.removeItem(atPath: file(key))) != nil { count = max(count - 1, -1) }
    }

    private static func dropOldest() {
        let all = pictures(folder).map { PathText.join(folder, $0) }
            .map { (path: $0, modified: Entry.stampOf($0)?.modified ?? .distantPast) }
            .sorted { $0.modified < $1.modified }
        for old in all.prefix(max(0, all.count - keepFiles + dropAtOnce)) { try? FileManager.default.removeItem(atPath: old.path) }
        count = min(all.count, keepFiles - dropAtOnce)
    }

    // 前の保存先に残っている絵を、今の保存先へ移す
    static func collect() {
        gate.lock()
        defer { gate.unlock() }
        let files = FileManager.default
        for place in SettingsStore.waiting() {
            if SettingsStore.isMissing { return }
            // 外してあるドライブは、次につないだ時に片付ける
            guard directoryExists(place) else { continue }
            let from = folder(in: place), to = folder
            if directoryExists(from) && !samePath(from, to) {
                try? files.createDirectory(atPath: to, withIntermediateDirectories: true)
                for name in pictures(from) {
                    let target = PathText.join(to, name)
                    if itemExists(target) { try? files.removeItem(atPath: PathText.join(from, name)) }
                    else { try? files.moveItem(atPath: PathText.join(from, name), toPath: target) }
                }
                if !pictures(from).isEmpty { continue } // 移し切れなかった。次の起動でまた試す
                if (try? files.contentsOfDirectory(atPath: from))?.isEmpty == true { try? files.removeItem(atPath: from) }
            }
            SettingsStore.collected(place)
            count = -1 // 数え直す
        }
    }
}

// 種類ごとの絵は拡張子で 1 回だけ、フォルダとアプリは 1 つずつ読む
@MainActor
enum Icons {
    private static var known: [String: NSImage] = [:]

    static let folder = NSWorkspace.shared.icon(for: .folder)

    static func icon(_ entry: Entry) -> NSImage {
        if entry.isFolder || entry.isPackage || entry.isLink { return icon(path: entry.fullPath) }
        return cached(entry.fileExtension) {
            NSWorkspace.shared.icon(for: UTType(filenameExtension: String(entry.fileExtension.dropFirst())) ?? .data)
        }
    }

    static func icon(path: String) -> NSImage { cached(path) { NSWorkspace.shared.icon(forFile: path) } }

    private static func cached(_ key: String, _ make: () -> NSImage) -> NSImage {
        if let image = known[key] { return image }
        if known.count > 2000 { known.removeAll() }
        let image = make()
        known[key] = image
        return image
    }
}
