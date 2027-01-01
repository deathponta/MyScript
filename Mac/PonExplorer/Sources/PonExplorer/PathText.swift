import Foundation

func samePath(_ a: String, _ b: String) -> Bool { a.caseInsensitiveCompare(b) == .orderedSame }

func directoryExists(_ path: String) -> Bool {
    var isDirectory: ObjCBool = false
    return FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory) && isDirectory.boolValue
}

// リンクの先が無くても、リンク自体があれば true
func itemExists(_ path: String) -> Bool {
    (try? FileManager.default.attributesOfItem(atPath: path)) != nil
}

enum PathText {
    // ドライブの一覧。他の行き先は全部絶対パスなので、取り違えない
    static let computer = "PC"

    static func name(_ path: String) -> String { (path as NSString).lastPathComponent }

    static func join(_ folder: String, _ name: String) -> String { (folder as NSString).appendingPathComponent(name) }

    // 起動ディスクか、つないだディスクの一番上
    static func isVolumeRoot(_ path: String) -> Bool {
        path == "/" || (path as NSString).deletingLastPathComponent == "/Volumes"
    }

    // ドライブの一番上より上は無い
    static func parent(_ path: String) -> String? {
        path == computer || isVolumeRoot(path) ? nil : (path as NSString).deletingLastPathComponent
    }

    // 貼り付けた文字列を絶対パスにする。パスとして読めなければ空文字
    static func normalize(_ input: String, currentFolder: String) -> String {
        var text = input.components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .first { !$0.isEmpty } ?? ""
        if text.count >= 2, let quote = text.first, quote == "\"" || quote == "'", text.last == quote {
            text = String(text.dropFirst().dropLast()).trimmingCharacters(in: .whitespaces)
        }
        if text.isEmpty { return "" }
        if text.caseInsensitiveCompare(computer) == .orderedSame { return computer } // 今のフォルダの中にある「PC」へは ./PC で行ける
        if text.lowercased().hasPrefix("file:"), let url = URL(string: text), url.isFileURL { text = url.path }
        text = expandVariables((text as NSString).expandingTildeInPath)
        if !text.hasPrefix("/") {
            if currentFolder == computer || currentFolder.isEmpty { return "" }
            text = join(currentFolder, text)
        }
        var parts: [Substring] = []
        for part in text.split(separator: "/") where part != "." {
            if part == ".." { _ = parts.popLast() } else { parts.append(part) }
        }
        return "/" + parts.joined(separator: "/")
    }

    // $HOME と ${HOME}。知らない名前はそのまま残す
    private static func expandVariables(_ text: String) -> String {
        guard text.contains("$"), let pattern = try? NSRegularExpression(pattern: "\\$(?:\\{(\\w+)\\}|(\\w+))") else { return text }
        var result = text
        let whole = NSRange(text.startIndex..., in: text)
        for match in pattern.matches(in: text, range: whole).reversed() {
            guard let range = Range(match.range, in: text),
                  let nameRange = Range(match.range(at: 1), in: text) ?? Range(match.range(at: 2), in: text),
                  let value = ProcessInfo.processInfo.environment[String(text[nameRange])] else { continue }
            result.replaceSubrange(range, with: value)
        }
        return result
    }

    static func formatSize(_ bytes: Int64) -> String {
        if bytes < 1024 { return "\(bytes) B" }
        let units = ["KB", "MB", "GB", "TB"]
        var value = Double(bytes) / 1024
        var unit = 0
        while value >= 1023.5 && unit < units.count - 1 {
            value /= 1024
            unit += 1
        }
        var digits = String(format: value < 9.95 ? "%.1f" : "%.0f", value)
        if digits.hasSuffix(".0") { digits.removeLast(2) }
        return "\(digits) \(units[unit])"
    }

    // 端数は切り上げる
    static func kilobytes(_ bytes: Int64) -> String { "\(((bytes + 1023) / 1024).formatted()) KB" }

    // path が folder 自身か、その下にある
    static func within(_ path: String, _ folder: String) -> Bool {
        samePath(path, folder)
            || path.range(of: folder.hasSuffix("/") ? folder : folder + "/", options: [.caseInsensitive, .anchored]) != nil
    }

    // path が folder のすぐ下にある
    static func isIn(_ path: String, _ folder: String) -> Bool {
        samePath((path as NSString).deletingLastPathComponent, folder)
    }

    // 拡張子の前に「_copy」を付ける。使われていれば「_copy2」から順に空きを探す
    static func copyName(_ name: String, isFolder: Bool, taken: (String) -> Bool) -> String {
        let found = isFolder ? "" : (name as NSString).pathExtension
        let suffix = found.isEmpty ? "" : "." + found
        let stem = String(name.dropLast(suffix.count))
        var copy = "\(stem)_copy\(suffix)"
        var number = 2
        while taken(copy) {
            copy = "\(stem)_copy\(number)\(suffix)"
            number += 1
        }
        return copy
    }

    static func crumbs(_ folder: String) -> [(name: String, path: String)] {
        var result: [(name: String, path: String)] = []
        var at: String? = folder
        while let path = at {
            result.insert((name(path), path), at: 0)
            at = parent(path)
        }
        return result
    }

    // 検索結果の「場所」。探し始めたフォルダからの道のりだけを出す
    static func relative(_ folder: String, to root: String) -> String {
        if samePath(folder, root) { return "このフォルダ" }
        guard within(folder, root) else { return folder }
        return String(folder.dropFirst(root.hasSuffix("/") ? root.count : root.count + 1))
    }
}
