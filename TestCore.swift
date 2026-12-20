import Foundation
import CryptoKit

@main
struct TestCore {
    static func main() throws {
        try Inventory.selfTest()
        print("Offline self-test passed")
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let fm = FileManager.default
        try fm.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: tmp) }
        let rows = try Inventory.names.enumerated().map { index, name -> Inventory.Item in
            let url = tmp.appendingPathComponent(name)
            try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            let data = Data(repeating: UInt8(index), count: index == 1 ? 2_100_000 : 8)
            try data.write(to: url)
            return .init(name: name, bytes: Int64(data.count),
                         sha256: SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined())
        }
        let doc = Inventory(schema: 1, version: "v1.2.3", files: rows)
        let data = try JSONEncoder().encode(doc)
        let loaded = try Inventory.parse(data)
        try loaded.verify(tmp) { _, _ in }
        for bad in [Data(), Data(repeating: 32, count: 16385),
                    try JSONEncoder().encode(Inventory(schema: 2, version: "v1.2.3", files: rows)),
                    try JSONEncoder().encode(Inventory(schema: 1, version: "v1.2.3", files: Array(rows.reversed())))] {
            precondition((try? Inventory.parse(bad)) == nil)
        }
        let first = tmp.appendingPathComponent(Inventory.names[0])
        try Data(repeating: 7, count: 8).write(to: first)
        do { try loaded.verify(tmp) { _, _ in }; fatalError("accepted changed content") }
        catch InventoryError.mismatch(_) {}
        try fm.removeItem(at: first)
        try fm.createSymbolicLink(at: first, withDestinationURL: tmp.appendingPathComponent(Inventory.names[1]))
        do { try loaded.verify(tmp) { _, _ in }; fatalError("accepted symlink") }
        catch InventoryError.inaccessible(_) {}
        if CommandLine.arguments.count == 3 {
            let ref = try Inventory.load(URL(fileURLWithPath: CommandLine.arguments[1]))
            try ref.verify(URL(fileURLWithPath: CommandLine.arguments[2])) { _, _ in }
        }
        print("ScanCore checks passed")
    }
}
