import Foundation

final class Tab {
    var folder: String
    var back: [String] = []
    var forward: [String] = []
    var fileExtension: String? // フィルタ
    var search = ""
    var index: SearchIndex?

    // 別のタブを見ている間の控え。entries が nil なら、まだ一度も読んでいない
    var entries: [Entry]?
    var selection: Set<String> = []
    var offset: CGFloat = 0

    init(_ folder: String) { self.folder = folder }

    var name: String { PathText.name(folder) }

    func dropIndex() {
        index?.stop()
        index = nil
    }
}

// 最近開いたフォルダ。新しい順。全部の窓で共通にし、ディスクへ書くのは窓を閉じる時だけ
enum RecentFolders {
    private static let limit = 10

    private static var visited: [String] = []
    private static var removed: Set<String> = [] // 小文字
    private static var saved: [String] = []

    static let changed = Notification.Name("PonExplorer.RecentFolders")
    private(set) static var items: [String] = []

    static func take(_ fromSettings: [String]) {
        saved = fromSettings
        show()
    }

    static func visit(_ folder: String) {
        if folder == PathText.computer { return }
        visited.removeAll { samePath($0, folder) }
        visited.insert(folder, at: 0)
        if visited.count > limit { visited.removeLast() }
        removed.remove(folder.lowercased())
        show()
    }

    static func remove(_ folder: String) {
        visited.removeAll { samePath($0, folder) }
        removed.insert(folder.lowercased())
        show()
    }

    // 件数の都合で出していない分も外す
    static func clear() {
        removed.formUnion((visited + saved).map { $0.lowercased() })
        visited.removeAll()
        show()
    }

    // 別に起動した PonExplorer が書いた分も残す
    static func merge(_ other: [String]) -> [String] {
        var seen: Set<String> = []
        let all = visited + other.filter { !removed.contains($0.lowercased()) }
        return Array(all.filter { !$0.isEmpty && seen.insert($0.lowercased()).inserted }.prefix(limit))
    }

    private static func show() {
        let next = merge(saved)
        if next == items { return }
        items = next
        NotificationCenter.default.post(name: changed, object: nil)
    }
}

// バージョンはここだけを直す。build.sh もここから読む
enum AppVersion {
    static let text = "1.0.3"

    // 更新履歴は新しい順
    static let history = """
    v1.0.3 (2027-01-01)
    ・Mac 版を追加。Windows 版 v1.0.3 と同じ機能
    """
}
