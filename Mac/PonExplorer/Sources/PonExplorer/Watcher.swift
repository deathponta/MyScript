import CoreServices
import Foundation

// 変化が続く間は待ち時間を倍々に延ばし、ディスクの読み取りを抑える。メインスレッドで使う
final class QuietTimer {
    private static let shortest = 0.5
    private static let longest = 30.0

    private let action: () -> Void
    private var interval = QuietTimer.shortest
    private var last: Date?
    private var waiting: DispatchWorkItem?

    init(_ action: @escaping () -> Void) { self.action = action }

    func schedule() {
        if waiting != nil { return }
        let busy = last.map { Date().timeIntervalSince($0) < interval * 2 } ?? false
        interval = busy ? min(interval * 2, QuietTimer.longest) : QuietTimer.shortest
        let work = DispatchWorkItem { [weak self] in
            guard let self else { return }
            waiting = nil
            last = Date()
            action()
        }
        waiting = work
        DispatchQueue.main.asyncAfter(deadline: .now() + interval, execute: work)
    }

    func stop() {
        waiting?.cancel()
        waiting = nil
    }
}

// 今のフォルダに物が増えた、減った、名前が変わった、を知らせる。中身の書き換えでは呼ばれない
final class FolderWatcher {
    private let source: DispatchSourceFileSystemObject

    init?(_ folder: String, changed: @escaping () -> Void) {
        let descriptor = open(folder, O_EVTONLY)
        if descriptor < 0 { return nil }
        source = DispatchSource.makeFileSystemObjectSource(fileDescriptor: descriptor, eventMask: [.write, .delete, .rename], queue: .main)
        source.setEventHandler(handler: changed)
        source.setCancelHandler { close(descriptor) }
        source.resume()
    }

    deinit { source.cancel() }
}

// フォルダの下の全部を見張る。メインスレッドで作り、メインスレッドで止める
final class TreeWatcher {
    struct Event {
        let path: String
        let flags: Int

        var changesNames: Bool {
            flags & (kFSEventStreamEventFlagItemCreated | kFSEventStreamEventFlagItemRemoved | kFSEventStreamEventFlagItemRenamed) != 0
        }
        var changesContent: Bool { flags & kFSEventStreamEventFlagItemModified != 0 }
    }

    private let root: String
    private let realRoot: String
    private let changed: ([Event], Bool) -> Void // 2 つ目は、取りこぼしがあったか
    private var stream: FSEventStreamRef?

    init(_ root: String, changed: @escaping ([Event], Bool) -> Void) {
        self.root = root
        self.changed = changed
        realRoot = Entry.realPath(root)
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(self).toOpaque(), retain: nil, release: nil, copyDescription: nil)
        let flags = kFSEventStreamCreateFlagUseCFTypes | kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagNoDefer
        stream = FSEventStreamCreate(nil, { _, info, count, paths, flags, _ in
            guard let info else { return }
            let watcher = Unmanaged<TreeWatcher>.fromOpaque(info).takeUnretainedValue()
            let names = Unmanaged<NSArray>.fromOpaque(paths).takeUnretainedValue() as? [String] ?? []
            watcher.receive(names, (0..<count).map { Int(flags[$0]) })
        }, &context, [realRoot] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 0.2, FSEventStreamCreateFlags(flags))
        guard let stream else { return }
        FSEventStreamSetDispatchQueue(stream, .main)
        FSEventStreamStart(stream)
    }

    deinit { stop() }

    func stop() {
        guard let stream else { return }
        FSEventStreamStop(stream)
        FSEventStreamInvalidate(stream)
        FSEventStreamRelease(stream)
        self.stream = nil
    }

    // 知らせは本当の場所のパスで届くので、見張り始めた時の書き方へ戻す
    private func receive(_ paths: [String], _ flags: [Int]) {
        let missed = kFSEventStreamEventFlagMustScanSubDirs | kFSEventStreamEventFlagUserDropped | kFSEventStreamEventFlagKernelDropped
        let events = zip(paths, flags).map { path, flag in
            Event(path: root == realRoot || !path.hasPrefix(realRoot) ? path : root + path.dropFirst(realRoot.count), flags: flag)
        }
        changed(events, flags.contains { $0 & missed != 0 })
    }
}
