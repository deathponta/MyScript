import Foundation

// 空白で区切った語を全部含む名前に当たる。* か ? を含む語は、名前全体と照合する
struct NameQuery {
    private enum Word {
        case part(String)
        case pattern([Character])
    }

    private let words: [Word]

    init(_ text: String) {
        words = text.split(whereSeparator: \.isWhitespace).map { word in
            word.contains("*") || word.contains("?") ? .pattern(Array(word.lowercased())) : .part(String(word))
        }
    }

    var isEmpty: Bool { words.isEmpty }

    func matches(_ name: String) -> Bool {
        words.allSatisfy { word in
            switch word {
            case .part(let text): return name.range(of: text, options: .caseInsensitive) != nil
            case .pattern(let pattern): return NameQuery.fits(Array(name.lowercased()), pattern)
            }
        }
    }

    private static func fits(_ name: [Character], _ pattern: [Character]) -> Bool {
        var n = 0, p = 0
        var star = -1, retry = 0
        while n < name.count {
            if p < pattern.count && pattern[p] == "*" {
                star = p
                retry = n
                p += 1
            } else if p < pattern.count && (pattern[p] == "?" || pattern[p] == name[n]) {
                n += 1
                p += 1
            } else if star >= 0 {
                retry += 1
                n = retry
                p = star + 1
            } else {
                return false
            }
        }
        return pattern[p...].allSatisfy { $0 == "*" }
    }
}

struct FilterChoice: Equatable {
    let fileExtension: String? // nil は絞らない
    let count: Int

    var label: String {
        guard let fileExtension else { return "none" }
        return fileExtension.isEmpty ? "拡張子なし (\(count))" : "\(fileExtension) (\(count))"
    }

    static func counted(_ entries: [Entry]) -> [FilterChoice] {
        var counts: [String: Int] = [:]
        for entry in entries where !entry.isFolder { counts[entry.fileExtension, default: 0] += 1 }
        return counts.map { FilterChoice(fileExtension: $0.key, count: $0.value) }.sorted { $0.fileExtension! < $1.fileExtension! }
    }
}

// folder は探す範囲。控えの根か、その下のフォルダ
struct SearchRequest {
    let folder: String
    let query: NameQuery
    let fileExtension: String?
    let order: EntryOrder
    let limit: Int
}

// rows は並べ替え済みの先頭 limit 件。total は拡張子で絞った後、found は絞る前の件数
struct SearchHits {
    let rows: [Entry]
    let total: Int
    let found: Int
    let scanned: Int
    let extensions: [FilterChoice]
}

// フォルダ以下の名前をメモリに控える。ディスクを読むのは最初の 1 回と、変化のあったフォルダだけ。ファイルには書かない
final class SearchIndex {
    private static let readers = 4
    private static let dirtyLimit = 5000

    let root: String
    var changed: (() -> Void)? // メインスレッドで呼ぶ

    private let showHidden: Bool
    private let gate = NSLock()
    private let walking = DispatchGroup()
    private let updating = DispatchQueue(label: "PonExplorer.SearchIndex")
    private var watcher: TreeWatcher?
    private var folders: [String: [Entry]] = [:]
    private var dirty: Set<String> = []
    private var lost = false
    private var finished = false
    private var stopped = false

    init(root: String, showHidden: Bool) {
        self.root = root
        self.showHidden = showHidden
        // 読んでいる間の変化も拾えるよう、先に見張る
        watcher = TreeWatcher(root) { [weak self] events, lost in self?.note(events, lost) }
        walking.enter()
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            readTree([root]) { self.folders[$0] = $1 }
            locked { finished = !stopped }
            walking.leave()
        }
    }

    // 読んでいる途中でも止まる
    func stop() {
        watcher?.stop()
        watcher = nil
        changed = nil
        locked { stopped = true }
    }

    var complete: Bool { locked { finished } }
    var isStale: Bool { locked { lost || !dirty.isEmpty } }

    // 読み終えた控えの中のフォルダなら、移っても読み直さずに済む
    func covers(_ folder: String) -> Bool { locked { finished && folders[folder] != nil } }

    func waitForWalk(_ seconds: Double) { _ = walking.wait(timeout: .now() + seconds) }

    // 途中でやめさせたい時は cancelled が true を返す。その時の結果は使わない
    func find(_ request: SearchRequest, cancelled: () -> Bool = { false }) -> SearchHits {
        let all: [[Entry]] = locked {
            samePath(request.folder, root) ? Array(folders.values) : folders.filter { PathText.within($0.key, request.folder) }.map(\.value)
        }
        var found: [Entry] = []
        for rows in all {
            if cancelled() { break }
            found += rows.filter { request.query.matches($0.name) }
        }
        let chosen = request.fileExtension.map { wanted in found.filter { !$0.isFolder && $0.fileExtension == wanted } } ?? found
        return SearchHits(rows: SearchIndex.first(chosen, request, cancelled), total: chosen.count, found: found.count,
                          scanned: all.reduce(0) { $0 + $1.count }, extensions: FilterChoice.counted(found))
    }

    // 全部を並べ替えると遅いので、先頭に入る物だけを残しながら 1 回なめる。kept は一番後ろの物が根に来るヒープ
    private static func first(_ found: [Entry], _ request: SearchRequest, _ cancelled: () -> Bool) -> [Entry] {
        let order = request.order
        guard found.count > request.limit else { return found.sorted(by: order.precedes) }
        var kept = Array(found.prefix(request.limit))

        func sink(_ start: Int) {
            var at = start
            while true {
                var last = at
                for child in [2 * at + 1, 2 * at + 2] where child < kept.count && order.precedes(kept[last], kept[child]) { last = child }
                if last == at { return }
                kept.swapAt(at, last)
                at = last
            }
        }

        for start in stride(from: kept.count / 2, through: 0, by: -1) { sink(start) }
        for (number, entry) in found.dropFirst(request.limit).enumerated() {
            if number % 1000 == 0 && cancelled() { break }
            guard order.precedes(entry, kept[0]) else { continue }
            kept[0] = entry
            sink(0)
        }
        return kept.sorted(by: order.precedes)
    }

    // 変化のあったフォルダだけを読み直す。終わるまで戻らない
    func update() {
        updating.sync {
            let (changed, all, ready): ([String], Bool, Bool) = locked {
                guard finished else { return ([], false, false) }
                defer {
                    dirty.removeAll()
                    lost = false
                }
                return (dirty.sorted { $0.count < $1.count }, lost, true)
            }
            guard ready else { return }
            guard all else {
                changed.forEach(refresh)
                return
            }
            var fresh: [String: [Entry]] = [:]
            readTree([root]) { fresh[$0] = $1 }
            locked { if !stopped { folders = fresh } }
        }
    }

    private func refresh(_ folder: String) {
        guard let before = locked({ folders[folder] }) else { return }
        guard let now = read(folder) else {
            forget(folder)
            return
        }
        let inside = SearchIndex.inside(now)
        let added = locked {
            folders[folder] = now
            return inside.filter { folders[$0] == nil }
        }
        for gone in Set(SearchIndex.inside(before)).subtracting(inside) { forget(gone) }
        readTree(added) { self.folders[$0] = $1 }
    }

    private func forget(_ folder: String) {
        locked { folders = folders.filter { !PathText.within($0.key, folder) } }
    }

    private static func inside(_ rows: [Entry]) -> [String] { rows.filter(\.canDescend).map(\.fullPath) }

    // 開けないフォルダは空として扱う。フォルダ自体が無ければ nil
    private func read(_ folder: String) -> [Entry]? {
        if let rows = try? Entry.read(folder, showHidden: showHidden) { return rows }
        return directoryExists(folder) ? [] : nil
    }

    // store は gate を取った状態で呼ぶ
    private func readTree(_ start: [String], store: @escaping (String, [Entry]) -> Void) {
        if start.isEmpty { return }
        let turn = NSCondition()
        var waiting = start
        var busy = 0
        DispatchQueue.concurrentPerform(iterations: SearchIndex.readers) { _ in
            while true {
                turn.lock()
                while waiting.isEmpty && busy > 0 { turn.wait() }
                guard !locked({ stopped }), let folder = waiting.popLast() else {
                    turn.broadcast()
                    turn.unlock()
                    return
                }
                busy += 1
                turn.unlock()

                let rows = read(folder)
                if let rows { locked { store(folder, rows) } }

                turn.lock()
                waiting += SearchIndex.inside(rows ?? [])
                busy -= 1
                turn.broadcast()
                turn.unlock()
            }
        }
    }

    private func note(_ events: [TreeWatcher.Event], _ missed: Bool) {
        let noted: Bool = locked {
            var noted = missed
            if missed { lost = true }
            for event in events where event.changesNames {
                for folder in [(event.path as NSString).deletingLastPathComponent, event.path] where !finished || folders[folder] != nil {
                    // 隠しフォルダの中など、控えていない場所の変化は無視する
                    dirty.insert(folder)
                    noted = true
                }
            }
            if dirty.count > SearchIndex.dirtyLimit {
                dirty.removeAll()
                lost = true
            }
            return noted
        }
        if noted { changed?() }
    }

    private func locked<T>(_ work: () -> T) -> T {
        gate.lock()
        defer { gate.unlock() }
        return work()
    }
}
