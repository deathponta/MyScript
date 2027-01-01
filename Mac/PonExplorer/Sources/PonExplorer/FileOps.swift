import AppKit

// from にあった物が to へ動いた
struct Change: Equatable {
    let from: String
    let to: String

    var canRevert: Bool { itemExists(to) && (!itemExists(from) || samePath(from, to)) }
}

struct UndoStep {
    let name: String
    let changes: [Change] // 空なら戻せない作業
    var isDelete = false // changes の to は、ごみ箱の中の場所
}

// ⌘Z で戻す作業。コピーは戻せないが、気付かないままもっと前の作業を戻さないよう覚えておく
enum UndoLog {
    private static let limit = 50
    private static var steps: [UndoStep] = []

    static let copied = UndoStep(name: "コピー", changes: [])

    static func note(_ step: UndoStep) {
        steps.append(step)
        if steps.count > limit { steps.removeFirst() }
    }

    static func take() -> UndoStep? { steps.popLast() }

    // 直前の作業で folder が動いた先。動いていなければ nil
    static func movedTo(_ folder: String) -> String? {
        guard let last = steps.last, !last.isDelete else { return nil }
        return last.changes.first { samePath($0.from, folder) && directoryExists($0.to) }?.to
    }
}

// 切り取ったまま、まだ貼り付けていないファイル。クリップボードが別の物に変わるまで絵を薄く出す
enum CutFiles {
    private static var paths: Set<String> = []
    private static var stamp = -1

    static var isCurrent: Bool { !paths.isEmpty && NSPasteboard.general.changeCount == stamp }

    static func has(_ path: String) -> Bool { !paths.isEmpty && paths.contains(path) && isCurrent }

    static func mark(_ cut: [String]) {
        paths = Set(cut)
        stamp = NSPasteboard.general.changeCount
    }

    static func clear() { paths = [] }
}

enum Clipboard {
    // Finder に貼ればファイル、文字の欄に貼れば絶対パスになる
    static func copyFiles(_ paths: [String]) {
        let board = NSPasteboard.general
        board.clearContents()
        board.writeObjects(paths.map { path in
            let item = NSPasteboardItem()
            item.setString(URL(fileURLWithPath: path).absoluteString, forType: .fileURL)
            item.setString(path, forType: .string)
            return item
        })
    }

    static func copyText(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    static func files(_ board: NSPasteboard = .general) -> [String] {
        let urls = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [NSURL] ?? []
        return urls.compactMap { $0.filePathURL?.path }
    }

    static var hasFiles: Bool {
        NSPasteboard.general.canReadObject(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])
    }
}

// 終わるまで戻らない。メインスレッドから直に呼ばない
enum FileOps {
    struct Outcome {
        var made: [String] = [] // できた物のパス
        var changes: [Change] = []
        var failures: [String] = []

        var failureText: String? {
            guard let first = failures.first else { return nil }
            return failures.count > 1 ? "\(first)\n他に \(failures.count - 1) 個" : first
        }
    }

    static func sameVolume(_ path: String, _ folder: String) -> Bool {
        var a = stat(), b = stat()
        return lstat(path, &a) == 0 && stat(folder, &b) == 0 && a.st_dev == b.st_dev
    }

    // into に同じ名前の物がある、入れる側のパス。into にもともとある物は数えない
    static func conflicts(_ paths: [String], into: String) -> [String] {
        paths.filter { !PathText.isIn($0, into) && itemExists(PathText.join(into, PathText.name($0))) }
    }

    // replacing に入っている物は、先にある物をごみ箱へ移してから入れる。
    // 元と同じフォルダへの移動は何もせず、コピーは「_copy」を付けて複製する
    static func transfer(_ paths: [String], into: String, move: Bool, replacing: Set<String> = []) -> Outcome {
        let files = FileManager.default
        var outcome = Outcome()
        for path in paths {
            let name = PathText.name(path)
            let beside = PathText.isIn(path, into)
            if beside && move { continue }
            if PathText.within(into, path) {
                outcome.failures.append("\(name): 自分自身の中には入れられない")
                continue
            }
            let isFolder = directoryExists(path) && !NSWorkspace.shared.isFilePackage(atPath: path)
            let to = PathText.join(into, beside ? PathText.copyName(name, isFolder: isFolder) { itemExists(PathText.join(into, $0)) } : name)
            var trashed: String?
            do {
                if itemExists(to) {
                    guard replacing.contains(path) else { throw PlainError("同じ名前の物がある") }
                    trashed = try trash(to)
                }
                if move { try files.moveItem(atPath: path, toPath: to) } else { try files.copyItem(atPath: path, toPath: to) }
                outcome.made.append(to)
                if move { outcome.changes.append(Change(from: path, to: to)) }
            } catch {
                // 入れ替えに失敗したら、先にあった物を戻す
                if let trashed, !itemExists(to) { try? files.moveItem(atPath: trashed, toPath: to) }
                outcome.failures.append("\(name): \(error.localizedDescription)")
            }
        }
        return outcome
    }

    static func recycle(_ paths: [String]) -> Outcome {
        var outcome = Outcome()
        for path in paths {
            do { outcome.changes.append(Change(from: path, to: try trash(path))) }
            catch { outcome.failures.append("\(PathText.name(path)): \(error.localizedDescription)") }
        }
        return outcome
    }

    private static func trash(_ path: String) throws -> String {
        var result: NSURL?
        try FileManager.default.trashItem(at: URL(fileURLWithPath: path), resultingItemURL: &result)
        guard let moved = result?.path else { throw PlainError("ごみ箱の中の場所が分からない") }
        return moved
    }

    // 動いた物を、元のフォルダの元の名前へ戻す
    static func restore(_ changes: [Change]) -> Outcome {
        var outcome = Outcome()
        for change in changes {
            do {
                try FileManager.default.moveItem(atPath: change.to, toPath: change.from)
                outcome.made.append(change.from)
            } catch { outcome.failures.append("\(PathText.name(change.from)): \(error.localizedDescription)") }
        }
        return outcome
    }

    // 作った物のパスを返す。contents が nil ならフォルダ
    static func create(_ name: String, in folder: String, contents: Data?) throws -> String {
        let stem = (name as NSString).deletingPathExtension, found = (name as NSString).pathExtension
        var path = PathText.join(folder, name)
        var number = 2
        while itemExists(path) {
            path = PathText.join(folder, "\(stem) \(number)" + (found.isEmpty ? "" : ".\(found)"))
            number += 1
        }
        if let contents { try contents.write(to: URL(fileURLWithPath: path), options: .withoutOverwriting) }
        else { try FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: false) }
        return path
    }

    // folder の中の names を、1 つの zip にまとめる
    static func zip(_ names: [String], in folder: String) throws -> String {
        let stem = names.count == 1 ? names[0] : "アーカイブ"
        var name = stem + ".zip"
        var number = 2
        while itemExists(PathText.join(folder, name)) {
            name = "\(stem) \(number).zip"
            number += 1
        }
        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        task.arguments = ["-q", "-r", "-y", "./" + name] + names.map { "./" + $0 }
        task.currentDirectoryURL = URL(fileURLWithPath: folder)
        try task.run()
        task.waitUntilExit()
        if task.terminationStatus != 0 { throw PlainError("zip が失敗した (\(task.terminationStatus))") }
        return PathText.join(folder, name)
    }
}
