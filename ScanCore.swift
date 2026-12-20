import Foundation
import CryptoKit

enum InventoryError: LocalizedError {
    case invalid, size(String), inaccessible(String), changed(String), mismatch(String)
    var errorDescription: String? {
        switch self {
        case .invalid: return "清单格式不正确，请用配套的 Windows 工具重新生成。"
        case let .size(name): return "\(name) 大小与清单不符。"
        case let .inaccessible(name): return "无法读取 \(name)，请确认文件已下载到本机。"
        case let .changed(name): return "\(name) 在检查过程中发生变化，请重试。"
        case let .mismatch(name): return "\(name) 的 SHA-256 与清单不一致。"
        }
    }
}

struct Inventory: Codable, Sendable {
    struct Item: Codable, Sendable {
        let name: String
        let bytes: Int64
        let sha256: String
    }
    static let names = ["release_info.json", "SlayTheSpire2.pck", "data_sts2_windows_x86_64/sts2.dll"]
    static let limits: [Int64] = [65536, 32 << 30, 256 << 20]
    let schema: Int
    let version: String
    let files: [Item]
    var total: Int64 { files.reduce(0) { $0 + $1.bytes } }

    // Known-answer test in a fresh, app-private temporary directory.
    // Three independent digests for 8 zero bytes, 2,100,000 ones and 8 twos.
    static func selfTest() throws {
        let sizes = [8, 2_100_000, 8]
        let digests = [
            "af5570f5a1810b7af78caf4bc70a660f0df51e42baf91d4de5b2328de0e83dfc",
            "fc088661776b326104fc5cf89e983865a718c0f7093a2035810576209c923e7d",
            "10ae0fdbf8c4f1f2b5e708fd7478abd2bf03b190edc878dc62ada645aa7e0310"
        ]
        let fm = FileManager.default
        let tmp = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: tmp, withIntermediateDirectories: false)
        defer { try? fm.removeItem(at: tmp) }
        let folder = tmp.appendingPathComponent("Sample", isDirectory: true)
        let rows = try names.enumerated().map { i, name -> Item in
            try Task.checkCancellation()
            let url = folder.appendingPathComponent(name)
            try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(repeating: UInt8(i), count: sizes[i]).write(to: url)
            return Item(name: name, bytes: Int64(sizes[i]), sha256: digests[i])
        }
        let manifest = tmp.appendingPathComponent("Test.json")
        try JSONEncoder().encode(Inventory(schema: 1, version: "v0.0.1", files: rows)).write(to: manifest)
        let parsed = try load(manifest)
        try parsed.verify(folder) { _, _ in }
        let middle = folder.appendingPathComponent(names[1])
        var changed = Data(repeating: 1, count: sizes[1])
        changed[changed.count - 1] = 0
        try changed.write(to: middle)
        do {
            try parsed.verify(folder) { _, _ in }
            throw InventoryError.invalid
        } catch InventoryError.mismatch(let name) where name == names[1] {}
        changed[changed.count - 1] = 1
        try changed.write(to: middle)
        try parsed.verify(folder) { _, _ in }
    }

    static func parse(_ data: Data) throws -> Inventory {
        guard data.count <= 16384,
              let doc = try? JSONDecoder().decode(Inventory.self, from: data),
              doc.schema == 1, doc.version.utf8.count <= 32,
              doc.version.range(of: #"^v?[0-9]+\.[0-9]+\.[0-9]+\z"#, options: .regularExpression) != nil,
              doc.files.map(\.name) == names else { throw InventoryError.invalid }
        for (file, limit) in zip(doc.files, limits) {
            guard file.bytes > 0, file.bytes <= limit, file.sha256.utf8.count == 64,
                  file.sha256.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) })
            else { throw InventoryError.invalid }
        }
        return doc
    }

    static func load(_ url: URL) throws -> Inventory {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        return try parse(file.read(upToCount: 16385) ?? Data())
    }

    // Only read the three known paths. Never follow a path supplied by an untrusted manifest.
    func verify(_ root: URL, progress: @Sendable (Int, Double) -> Void) throws {
        let base = root.standardizedFileURL.resolvingSymlinksInPath()
        var done: Int64 = 0
        for (index, path) in Self.names.enumerated() {
            try Task.checkCancellation()
            var url = base
            let expected = files[index]
            for component in path.split(separator: "/") {
                url.appendPathComponent(String(component))
                let attrs = try url.resourceValues(forKeys: [.isSymbolicLinkKey])
                guard attrs.isSymbolicLink != true else { throw InventoryError.inaccessible(path) }
            }
            let keys: Set<URLResourceKey> = [.isRegularFileKey, .fileSizeKey, .contentModificationDateKey]
            let before = try url.resourceValues(forKeys: keys)
            guard before.isRegularFile == true else { throw InventoryError.inaccessible(path) }
            guard before.fileSize == Int(expected.bytes) else { throw InventoryError.size(path) }
            let file = try FileHandle(forReadingFrom: url)
            defer { try? file.close() }
            var hash = SHA256()
            var count: Int64 = 0
            var last: Int64 = 0
            progress(index, Double(done) / Double(total))
            while true {
                try Task.checkCancellation()
                let n: Int = try autoreleasepool {
                    guard let block = try file.read(upToCount: 1 << 20), !block.isEmpty else { return 0 }
                    hash.update(data: block)
                    return block.count
                }
                if n == 0 { break }
                count += Int64(n)
                if count > expected.bytes { throw InventoryError.changed(path) }
                if count - last >= 16 << 20 {
                    last = count
                    progress(index, Double(done + count) / Double(total))
                }
            }
            url.removeAllCachedResourceValues()
            let after = try url.resourceValues(forKeys: keys)
            guard count == expected.bytes, after.fileSize == before.fileSize,
                  after.contentModificationDate == before.contentModificationDate
            else { throw InventoryError.changed(path) }
            let digest = hash.finalize().map { String(format: "%02x", $0) }.joined()
            guard digest == expected.sha256 else { throw InventoryError.mismatch(path) }
            done += count
            progress(index + 1, Double(done) / Double(total))
        }
    }
}
