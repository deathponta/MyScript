import Foundation
import UniformTypeIdentifiers

struct FileStamp: Equatable {
    let modified: Date
    let size: Int64
}

final class Entry {
    let name: String
    let folder: String
    let isFolder: Bool
    private(set) var modified: Date
    private(set) var size: Int64
    let canDescend: Bool // リンクの先へは入らない。輪になっていると終わらなくなる
    let isPackage: Bool // .app など。中身はフォルダだが、ファイルとして扱う
    let isLink: Bool
    let isHidden: Bool

    let drive: String? // ドライブなら "/" か "/Volumes/名前"
    let driveType: String
    let total: Int64 // ドライブの容量。分からなければ 0。その時の size は空き容量

    let fullPath: String
    let fileExtension: String // 小文字で、点から始まる。無ければ空

    init(name: String, folder: String, isFolder: Bool, modified: Date = .distantPast, size: Int64 = 0, canDescend: Bool = false,
         isPackage: Bool = false, isLink: Bool = false, isHidden: Bool = false, drive: String? = nil, driveType: String = "", total: Int64 = 0) {
        self.name = name
        self.folder = folder
        self.isFolder = isFolder
        self.modified = modified
        self.size = size
        self.canDescend = canDescend
        self.isPackage = isPackage
        self.isLink = isLink
        self.isHidden = isHidden
        self.drive = drive
        self.driveType = driveType
        self.total = total
        fullPath = drive ?? PathText.join(folder, name)
        let found = isFolder ? "" : (name as NSString).pathExtension
        fileExtension = found.isEmpty ? "" : "." + found.lowercased()
    }

    var used: Double { total > 0 ? 1 - Double(size) / Double(total) : 0 }
    var spaceText: String { total > 0 ? "空き \(PathText.formatSize(size)) / \(PathText.formatSize(total))" : "" }
    var driveHint: String { "\(drive ?? "")\n\(spaceText)" }
    var modifiedText: String { drive == nil ? Entry.dates.string(from: modified) : "" }
    var sizeText: String { isFolder || isPackage ? "" : PathText.kilobytes(size) }
    var typeText: String { drive != nil ? driveType : isFolder ? "フォルダ" : TypeNames.name(fileExtension) }
    var stamp: FileStamp { FileStamp(modified: modified, size: size) }

    func update(_ stamp: FileStamp) {
        modified = stamp.modified
        size = stamp.size
    }

    private static let dates: DateFormatter = {
        let format = DateFormatter()
        format.dateFormat = "yyyy/MM/dd H:mm"
        return format
    }()

    private static let keys: Set<URLResourceKey> = [.isDirectoryKey, .isPackageKey, .isSymbolicLinkKey, .isHiddenKey, .contentModificationDateKey, .fileSizeKey]

    // macOS が書く物。隠しファイルを表示にしていても出さない
    private static let guarded: Set<String> = [".DS_Store", ".localized", "Icon\r"]

    // フォルダの一覧だけで済ませ、ファイルの中身には触らない
    static func read(_ folder: String, showHidden: Bool) throws -> [Entry] {
        if folder == PathText.computer { return drives() }
        let options: FileManager.DirectoryEnumerationOptions = showHidden ? [] : [.skipsHiddenFiles]
        let urls = try FileManager.default.contentsOfDirectory(at: URL(fileURLWithPath: realPath(folder), isDirectory: true),
                                                               includingPropertiesForKeys: Array(keys), options: options)
        return urls.compactMap { url in
            let name = url.lastPathComponent
            if guarded.contains(name) { return nil }
            let values = try? url.resourceValues(forKeys: keys)
            let isLink = values?.isSymbolicLink ?? false
            let isDirectory = isLink ? directoryExists(url.path) : values?.isDirectory ?? false
            let isPackage = isDirectory && !isLink && (values?.isPackage ?? false)
            return Entry(name: name, folder: folder, isFolder: isDirectory && !isPackage,
                         modified: values?.contentModificationDate ?? .distantPast,
                         size: isDirectory ? 0 : Int64(values?.fileSize ?? 0),
                         canDescend: isDirectory && !isPackage && !isLink, isPackage: isPackage, isLink: isLink,
                         isHidden: values?.isHidden ?? name.hasPrefix("."))
        }
    }

    // リンクのフォルダの中も読めるよう、本当の場所に直す
    static func realPath(_ path: String) -> String {
        guard let found = realpath(path, nil) else { return path }
        defer { free(found) }
        return String(cString: found)
    }

    // 応答しないネットワークドライブは待たず、名前だけで出す
    private static func drives() -> [Entry] {
        let urls = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: nil, options: [.skipHiddenVolumes]) ?? []
        let gate = NSLock()
        let group = DispatchGroup()
        var described: [String: Entry] = [:]
        for url in urls {
            DispatchQueue.global().async(group: group) {
                let entry = describe(url, ask: true)
                gate.lock()
                described[url.path] = entry
                gate.unlock()
            }
        }
        _ = group.wait(timeout: .now() + 1.5)
        gate.lock()
        defer { gate.unlock() }
        return urls.map { described[$0.path] ?? describe($0, ask: false) }
    }

    private static func describe(_ url: URL, ask: Bool) -> Entry {
        let values = ask ? try? url.resourceValues(forKeys: [.volumeNameKey, .volumeTotalCapacityKey, .volumeAvailableCapacityKey,
                                                             .volumeIsLocalKey, .volumeIsRemovableKey, .volumeIsEjectableKey]) : nil
        let type: String
        if values == nil { type = "ドライブ" }
        else if values?.volumeIsLocal == false { type = "ネットワーク ドライブ" }
        else if values?.volumeIsRemovable == true || values?.volumeIsEjectable == true { type = "リムーバブル ディスク" }
        else { type = "ローカル ディスク" }
        let label = values?.volumeName ?? url.lastPathComponent
        return Entry(name: "\(label.isEmpty ? type : label) (\(url.path))", folder: PathText.computer, isFolder: true,
                     size: Int64(values?.volumeAvailableCapacity ?? 0), drive: url.path, driveType: type, total: Int64(values?.volumeTotalCapacity ?? 0))
    }

    // 今の更新日時とサイズ。ファイルが無ければ nil
    static func stampOf(_ path: String) -> FileStamp? {
        guard let values = try? URL(fileURLWithPath: path).resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey, .isDirectoryKey]),
              let modified = values.contentModificationDate else { return nil }
        return FileStamp(modified: modified, size: values.isDirectory == true ? 0 : Int64(values.fileSize ?? 0))
    }
}

// 「種類」の列の文字。拡張子ごとに 1 回だけ調べる
enum TypeNames {
    private static let gate = NSLock()
    private static var known: [String: String] = [:]

    static func name(_ fileExtension: String) -> String {
        if fileExtension.isEmpty { return "ファイル" }
        gate.lock()
        defer { gate.unlock() }
        if let name = known[fileExtension] { return name }
        let bare = String(fileExtension.dropFirst())
        let name = UTType(filenameExtension: bare)?.localizedDescription ?? "\(bare.uppercased()) ファイル"
        known[fileExtension] = name
        return name
    }
}

enum SortColumn { case name, location, modified, type, size }

struct EntryOrder {
    let column: SortColumn
    let descending: Bool

    func compare(_ a: Entry, _ b: Entry) -> ComparisonResult {
        // ドライブの一覧に出ていない列の順では、逆さに並んで見えるだけになる
        if let first = a.drive, let second = b.drive, column == .modified || column == .location { return first.localizedStandardCompare(second) }
        // 新しい順では、最新のファイルを一番上に出す
        if a.isFolder != b.isFolder { return a.isFolder == (column == .modified && descending) ? .orderedDescending : .orderedAscending }
        var order: ComparisonResult
        switch column {
        case .name: order = .orderedSame
        case .location: order = a.folder.localizedStandardCompare(b.folder)
        case .modified: order = a.modified.compare(b.modified)
        case .type: order = a.typeText.localizedStandardCompare(b.typeText)
        case .size: order = a.size == b.size ? .orderedSame : a.size < b.size ? .orderedAscending : .orderedDescending
        }
        if order == .orderedSame { order = (a.drive ?? a.name).localizedStandardCompare(b.drive ?? b.name) }
        if order == .orderedSame { order = a.folder.compare(b.folder) } // 検索では同じ名前が並ぶ
        guard descending else { return order }
        return order == .orderedAscending ? .orderedDescending : order == .orderedDescending ? .orderedAscending : .orderedSame
    }

    func precedes(_ a: Entry, _ b: Entry) -> Bool { compare(a, b) == .orderedAscending }
}
