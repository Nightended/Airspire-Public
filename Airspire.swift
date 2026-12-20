import SwiftUI
import UniformTypeIdentifiers

@main
struct AirspireApp: App {
    var body: some Scene {
        WindowGroup { LibraryView().preferredColorScheme(.dark) }
    }
}

@MainActor
final class Library: ObservableObject {
    @Published var doc: Inventory?
    @Published var done = 0
    @Published var progress = 0.0
    @Published var busy = false
    @Published var message = "首次使用可直接运行离线自测。检查本机文件时，请先选择 Windows 工具生成的 JSON 清单。"
    @Published var testing = false
    @Published var tested = false
    @Published var failed = false
    private var work: Task<Void, Never>?
    private var generation = UUID()

    func cancel() {
        generation = UUID()
        work?.cancel()
        work = nil
        busy = false
        testing = false
        tested = false
        failed = false
        done = 0
        progress = 0
        message = "已停止，文件没有改动。"
    }

    func runTest() {
        cancel()
        let current = generation
        doc = nil
        busy = true
        testing = true
        message = "正在用临时样本检查读取、错误识别和恢复…"
        work = Task.detached(priority: .userInitiated) { [weak self] in
            do {
                try Inventory.selfTest()
                await self?.testFinished(current)
            } catch {
                await self?.problem(current, "离线自测失败，请检查本机可用空间后重试。")
            }
        }
    }

    private func testFinished(_ id: UUID) {
        guard generation == id else { return }
        work = nil
        busy = false
        testing = false
        tested = true
        message = "离线自测通过。仅使用临时样本，未读取游戏文件。"
    }

    func select(_ url: URL, folder: Bool) {
        cancel()
        let current = generation
        if !folder { doc = nil }
        let selected = doc
        busy = true
        message = folder ? "逐项读取并计算 SHA-256…" : "读取清单…"
        work = Task.detached(priority: .userInitiated) { [weak self] in
            let scoped = url.startAccessingSecurityScopedResource()
            defer { if scoped { url.stopAccessingSecurityScopedResource() } }
            do {
                try Task.checkCancellation()
                if folder, let inventory = selected {
                    try inventory.verify(url) { [weak self] count, percent in
                        Task { @MainActor [weak self] in
                            guard let self, self.generation == current, self.busy else { return }
                            self.done = max(self.done, count)
                            self.progress = max(self.progress, percent)
                        }
                    }
                    await self?.finish(current, inventory, verified: true)
                } else {
                    let inventory = try Inventory.load(url)
                    await self?.finish(current, inventory, verified: false)
                }
            } catch {
                let reason = (error as? InventoryError)?.errorDescription ?? "无法读取。请检查本机目录、文件名和文件访问权限。"
                await self?.problem(current, reason)
            }
        }
    }

    private func finish(_ id: UUID, _ inventory: Inventory, verified: Bool) {
        guard generation == id else { return }
        doc = inventory
        busy = false
        work = nil
        done = verified ? 3 : 0
        progress = verified ? 1 : 0
        message = verified ? "三项文件与清单一致。尚未测试游戏兼容性。" : "清单已读取。可选取本机目录核对实际文件。"
    }

    private func problem(_ id: UUID, _ text: String) {
        guard generation == id else { return }
        testing = false
        tested = false
        busy = false
        failed = true
        work = nil
        message = text
    }
}

struct LibraryView: View {
    @StateObject private var library = Library()
    @State private var showing = false
    @State private var folder = false
    @Environment(\.horizontalSizeClass) private var width
    private let mint = Color(red: 0.39, green: 0.88, blue: 0.76)
    private let surface = Color(red: 0.09, green: 0.15, blue: 0.18)
    private let titles = ["版本信息", "游戏资源", "程序文件"]
    private let symbols = ["doc.text", "shippingbox", "cpu"]

    var body: some View {
        ZStack {
            LinearGradient(colors: [Color(red: 0.045, green: 0.11, blue: 0.14), .black],
                           startPoint: .topLeading, endPoint: .bottomTrailing).ignoresSafeArea()
            ScrollView {
                VStack(alignment: .leading, spacing: 30) {
                    HStack {
                        Image(systemName: "triangle.fill").foregroundStyle(mint)
                        Text("AIRSPIRE").font(.headline).tracking(3)
                        Spacer()
                        Label("本地检查", systemImage: "lock").font(.subheadline)
                    }
                    Divider()
                    if width == .regular {
                        HStack(alignment: .top, spacing: 30) {
                            controls.frame(maxWidth: 330)
                            contents
                        }
                    } else {
                        controls
                        contents
                    }
                    Divider()
                    Text("此版本只检查文件，不含游戏引擎，不会执行 DLL。请选择「我的 iPad」中的文件，避免使用云盘。")
                        .font(.footnote).foregroundStyle(.secondary)
                }.padding(width == .regular ? 40 : 20).frame(maxWidth: 1150)
            }
        }
        .tint(mint)
        .fileImporter(isPresented: $showing, allowedContentTypes: folder ? [.folder] : [.json],
                      allowsMultipleSelection: false) { result in
            switch result {
            case .success(let urls):
                if let url = urls.first { library.select(url, folder: folder) }
            case .failure(let error):
                guard (error as NSError).code != NSUserCancelledError else { return }
                library.cancel()
                library.failed = true
                library.message = "无法打开所选项目，请从「我的 iPad」重试。"
            }
        }
    }

    private var controls: some View {
        VStack(alignment: .leading, spacing: 20) {
            Text("游戏文件").font(.largeTitle.bold())
            Text(library.doc?.version ?? "未选择版本").font(.title2.monospacedDigit()).foregroundStyle(mint)
            Text(library.message).foregroundStyle(library.failed ? Color.orange : Color.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if library.busy {
                if library.testing { ProgressView() } else { ProgressView(value: library.progress) }
                Button("停止检查") { library.cancel() }.buttonStyle(.bordered)
            } else {
                if library.doc == nil {
                    Button(action: { library.runTest() }) {
                        Label("运行离线自测", systemImage: "checkmark.shield")
                            .frame(maxWidth: .infinity)
                    }.buttonStyle(.bordered)
                }
                Button {
                    folder = false
                    showing = true
                } label: {
                    Label(library.doc == nil ? "选择清单" : "更换清单", systemImage: "doc.badge.plus")
                        .frame(maxWidth: .infinity)
                }.buttonStyle(.borderedProminent).foregroundStyle(.black)
                Button {
                    folder = true
                    showing = true
                } label: {
                    Label("核对本机文件夹", systemImage: "folder").frame(maxWidth: .infinity)
                }.buttonStyle(.bordered).disabled(library.doc == nil)
            }
        }.controlSize(.large).frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder private var contents: some View {
        if library.tested {
            VStack(alignment: .leading, spacing: 20) {
                Text("自测结果").font(.headline)
                ForEach(["三项样本与清单一致", "已识别同大小文件的内容变化", "还原后复测通过"], id: \.self) { item in
                    Divider()
                    Label(item, systemImage: "checkmark.circle.fill").foregroundStyle(mint)
                }
            }.padding(22).frame(maxWidth: .infinity, alignment: .leading)
                .background(surface, in: RoundedRectangle(cornerRadius: 20))
        } else {
            inventoryView
        }
    }

    private var inventoryView: some View {
        VStack(alignment: .leading, spacing: 20) {
            HStack {
                Text("清单内容").font(.headline)
                Spacer()
                Text("\(library.done) / 3 已核对").font(.subheadline.monospacedDigit()).foregroundStyle(mint)
            }
            ForEach(0..<3, id: \.self) { i in
                let item = library.doc?.files[i]
                Divider()
                HStack(alignment: .top, spacing: 14) {
                    Image(systemName: symbols[i]).font(.title2).foregroundStyle(mint).frame(width: 30)
                    VStack(alignment: .leading, spacing: 6) {
                        Text(titles[i]).font(.headline)
                        Text(Inventory.names[i]).font(.caption.monospaced()).foregroundStyle(.secondary)
                        if let item {
                            Text(ByteCountFormatter.string(fromByteCount: item.bytes, countStyle: .file))
                                .font(.subheadline)
                            Text("SHA-256  \(item.sha256.prefix(12))…").font(.caption.monospaced()).foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    Image(systemName: i < library.done ? "checkmark.circle.fill" : "circle")
                        .foregroundStyle(i < library.done ? mint : Color.secondary)
                        .accessibilityLabel(i < library.done ? "已核对" : "未核对")
                }
            }
        }.padding(22).frame(maxWidth: .infinity, alignment: .leading)
            .background(surface, in: RoundedRectangle(cornerRadius: 20))
    }
}
