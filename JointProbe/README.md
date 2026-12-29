# Airspire 联合探针

公开工作流使用 Godot 4.5.1 .NET、Xcode 26.3 和 .NET SDK 9.0.313。探针仅使用构建时生成的合成 PCK、托管程序集与自制场景。

产物包含未签名的 `AirspireLab.ipa`、合成样本 `AirspireLab.zip`、校验和、验包报告及依赖许可。先验证 `SHA256SUMS`，再将匹配的样本 ZIP 用于对应版本的探针。使用自己的设备进行签名和安装。

公开构建只验证软件包。真机上可单独验证合成场景 A → B → A、托管脚本回读和输入。Spine、FMOD 和原版游戏文件不随公开探针分发。

## 本地通用启动器与独立模组包

本地处理新版 Mod Lab 构建时给 `JointProbe.repack_ios` 传入 `--runtime-dir`，目录内需有匹配的 `AirspireDeps.zip` 和 `Airspire-Harmony.bin`。打包器只加入这两个经过校验的运行文件和许可，原有本地插件合并流程保持不变。启动时只读使用应用包内的运行文件。首次导入自己的游戏本体后即可启动。外部诊断样本仅供手动 A/B 探针使用。不要上传本地 IPA、游戏、插件或模组包。

在「模组 → 导入 MOD」选一个任意文件名的 ZIP。独立的模组 ZIP 可位于压缩包根目录或不同层级的任意合法子目录中，支持中文、空格和大小写不同的 ZIP 扩展名。只展开一层子包，按内部清单识别模组。说明文档（TXT、MD）和常见系统元数据不参与安装。可附带一个经摘要校验的 RitsuLib 适配文件（.bin）。外层上限 128 MiB，单包仍为 64 MiB。导入会校验本包内的依赖关系，保留已有选择，新增模组默认关闭。启用后从首页启动即可。关闭模组总开关可回到原版。外置 QuickRestart 已从选择列表移除，原组合包只导入 BaseLib。启用 QuickSL 时由它接管重启。

## 合并构建与验收

多个本地提交可一次推送至 main，触发一次默认的通用 Mod Lab 构建。若只需运行测试，在推送的最后一条提交说明中加入 `[tests-only]`。手动运行仍可构建。

M2.19.2 默认启用增量构建。首次生成托管程序集后，iOS 宿主编译与 Godot 导出可并行执行，两者都成功才会组包。后续如果只改已有 C# 文件的内容，可复用未签名的 Godot 引擎和启动器资源，跳过模板下载、Godot 导出和对应的 Xcode 编译。每轮都重新生成托管程序集、Mono 桥接库和 iOS 宿主，执行 Mod Lab 元数据更新检查和最终验包。

缓存按设备方案、工具链、原生桥接、资源和脚本路径区分。恢复时复核文件清单、SHA-256、设备类型、链接、导出符号及 PCK 内容。缺失或校验失败时重新导出。公开 NuGet 包、编辑器和模板单独缓存，使用编辑器和模板前复验 SHA-256。手动勾选 `cold_build` 可关闭这些缓存并恢复串行全量构建。

在 Actions 摘要或单独的 `Build-Timings-r…-a…` 产物中查看分段耗时。确认出现 `Engine cache stored` 后，在下一轮兼容构建中检查 `Engine cache hit` 和实际总耗时。并行阶段存在重叠，不能直接相加。

公开通用 Mod Lab 测试包默认设置 `MtouchUseLlvm=false`，仍使用 Release、原有 Mono AOT 范围及解释器。实际速度和游戏帧率需实测。手动勾选 `optimized_host` 可保留缓存并恢复 SDK 默认 LLVM 优化，`cold_build` 也会恢复该优化。普通通用版和 iPad 专版保持 SDK 默认设置。计时报告中的 `HOST target` 是宿主内部 MSBuild 目标的毫秒统计，已包含在 `dotnet-ios-host` 中。

建议同一个安装包先以默认配置运行，再逐项启用实验功能。第二次构建留给实机问题修复。

1. 在「设置 → 系统 → 查看日志」检查最近事件、资源、模组、异常与启动耗时。预览只读启动日志末尾 256 KiB，每类最多 60 条白名单记录。totalMs 从点击启动起算，包含可能的恢复确认等待，gameMs 从启动 NGame 起算。
2. 在「设置 → 操作」选择触屏优化，分别检查选牌、商店确认和拖动取消。打开点击预览与长按读牌后，轻点手牌显示预览，长按松开查看详情。时长可设为 350、500 或 750 毫秒。双指查看默认关闭，单独开启时，按住一张手牌，用另一指轻点屏幕，再松开第一指。验证拖动、取消和出牌时不弹窗。
3. 「设置 → 存档」可以开启自动快照。在启动游戏前、游戏菜单正常退出并完成保存后检查变更。强制关闭或系统回收进程不会触发退出快照。「立即创建」与自动快照合计保留最近五份，内容与最新快照一致时跳过。手动备份、导入的存档和覆盖前备份单独保留。要跨次启动保留开关，请保存启动预设。
4. 「设置 → 画面」保留既有默认帧率，可单独试用 60 FPS 或空闲与温度限帧。启用保护后，无操作 2 秒或系统温度等级 2 时上限 30，等级 3 时上限 20。HUD 显示系统等级 0–3。以上选项可另存为启动预设。

## iPhone 和 iPad 测试版

推送到 `main`、在 **Airspire Public CI → Run workflow** 手动构建，或在 Mac 上直接运行 `JointProbe/build.sh`，均默认选择 `modlab`。产物名称含 `-modlab-`，可安装到 iOS / iPadOS 16.0 及以上的 arm64 iPhone 和 iPad，并提供本地 Mod 功能。手动构建时也可以选择 `universal` 生成原版通用测试版 `Airspire Test`，或选择 `ipad` 生成 iPad 专版 `Airspire Lab`。

原版通用测试版使用独立标识 `app.airspire.jointprobe.universal`。签名时保留该标识，它可与其他版本并存，并使用独立的存档和缓存。将它的配套样本 ZIP 和本地测试输入放入文件 App 中的 `Airspire Test` 目录。

iPhone 上通过启动校验后，启动器请求系统切到横屏。游戏期间支持左右两种横屏方向。iPhone 在启动器页面、iPad 在启动和游戏期间的方向均跟随设备。

启动器首页和存档、预设、Mod 页面都可纵向滚动。首页的启动选项在窄屏用单列，在宽屏用双列。Mod Lab 首页可直接打开 **本地 Mod**，资源和运行时探针在 **诊断工具** 下展开。

真机启动日志中的 `DISPLAY` 记录进入游戏前及主菜单的机型、系统版本、窗口、视口和安全区。它用于定位横屏时的画面遮挡与触点偏移。Actions 日志中的 `BUILD START` 和 `BUILD END` 标记主要编译阶段及耗时。

## 本地补包与复现

在仓库根目录执行下列命令。公开压缩包的 SHA-256 使用 Actions 发布的值，插件供体的 SHA-256 使用本地留存的已验证值。输出目录的上一级须已存在。补包会核验 Godot 绑定、三个插件和匹配的样本，生成未签名 IPA、样本 ZIP 和校验记录。

```sh
python -B -m JointProbe.repack_ios PUBLIC_ARTIFACT.zip LOCAL_DONOR.ipa NEW_OUTPUT_DIR --artifact-sha256 PUBLIC_SHA256 --donor-sha256 DONOR_SHA256
```

用同一份公开包和本地供体重做时，可加 `--expected-ipa-sha256 BASELINE_SHA256` 核对产物。Actions 将构建编号和尝试次数写入应用和样本。从同一提交重新构建后，使用新一轮的公开包与配套样本验收。

## 启动器语言

启动器首次打开使用简体中文。构建时会校验并打包 Noto Sans CJK SC，启动器在离线状态下也能显示中文。可在 **设置 → 系统** 切换到 **English**，选择会保存在本机。游戏本体的语言继续在游戏设置中选择。[Noto Sans CJK 许可](NotoSansCJK-OFL.txt)

## 本地游戏版本与存档

首页显示当前游戏版本、缺少的文件和最近一次完整校验的结果。**启动游戏**会在启动前再校验游戏文件。当前支持 Windows v0.115.0。iPad 横屏在启动卡两侧显示本地 Mod 和本地存档，下方排列游戏维护、高级功能、启动与诊断三组入口。iPhone 纵向排列同一组入口。

底部常驻首页、模组、版本、设置和关于。版本入口打开本地游戏文件与备份，关于显示构建标识。设置中的画面页可直接选择均衡或原生清晰，iPad 还可选择自适应、4:3 或 16:9。操作页可在触控辅助和原版操作之间切换。读牌字号提供 100%、120%、140% 三档，关闭辅助后停用。调整可直接用于下一次启动，跨次保留请保存至启动预设。

在 iPhone 或 iPad 上选择 **游戏维护 → 导入本体**，会打开系统「文件」选择器。选择包含 `release_info.json`、`SlayTheSpire2.pck` 和 `data_sts2_windows_x86_64/sts2.dll` 的目录。启动器复制这三个文件，通过大小和 SHA-256 校验后才启用，原有游戏目录会归档为备份。游戏依赖 `AirspireDeps.zip` 放在应用目录下。桌面探针从应用目录下的 `Game Import` 导入。

游戏文件和存档的备份列表显示日期和大小。在 **高级功能 → 游戏文件** 选择游戏备份后，点 **回退游戏版本** 并确认，所选备份通过完整校验后才会启用，当前游戏目录会归档为新的备份。

选择游戏备份时，页面会根据该目录的版本文件识别版本。回退时仍会完整校验游戏文件。当前兼容 Windows v0.115.0。

在 iPhone 或 iPad 上点 **游戏维护 → 导入存档**，从系统「文件」直接选择带 `default/` 根目录的存档 ZIP。首页 **导出存档** 导出当前档。点右上角 **存档管理** 直达 **设置 → 存档**，点 **导出存档** 导出当前档，或从下拉列表中选择备份或快照，再点 **导出所选备份或快照**，到系统「文件」中选择保存位置。导入的 ZIP 会加入存档备份列表。单个 ZIP 最多包含 4096 项，解包后的文件总大小上限为 256 MiB。选择 **恢复备份** 并确认后，当前档会先归档。桌面探针仍从应用目录读取和导出 ZIP。

同一应用内可双向复制 `default/1/profileN` 与 `default/1/modded/profileN`。确认后所有源槽会覆盖目标同编号槽，保留源槽、其他目标槽和账号设置。复制在临时目录中完成，校验通过后再切换，旧的完整存档目录保留为可恢复备份。依赖模组的对局在原版中可能无法继续。普通版和 Mod Lab 的应用容器相互独立，跨应用请通过存档 ZIP 迁移。

在 **游戏维护 → 全解锁** 确认后，下一次正常启动会对原版游戏实际打开的档案运行内置的 `unlock all`，解锁图鉴、时间线和进阶难度。Airspire 会在执行前自动备份本地存档并校验保存结果。当前对局和其他档案的进度会保留。启动前可以点 **取消解锁**，执行后可从 **设置 → 存档** 恢复备份。

## 本地 Mod Lab

下载默认的 `-modlab-` 产物后，使用本地补包流程。建议签名时保留标识 `app.airspire.jointprobe.modlab`，方便覆盖更新并继续使用同一存档。新版由构建配置识别 Mod Lab，签名工具也可使用一个与原版测试应用不同的标识。Build 14.1 及之前的 Mod Lab 需要保留原标识才能显示「本地 Mod」。安装后显示为 **Airspire Mod Lab**，首次使用需在自己的目录中导入游戏和配套依赖。

进入 **本地 Mod → 导入 MOD**，从「文件」选择包。导入通过后选中它，回首页启动游戏。可勾选多个不冲突的纹理包，也可搭配受支持的 DLL 组合。所有纹理包合计最多 32 张图片，ZIP 和解码容量各限 64 MiB。拒绝同 ID 和同路径覆盖。重新打开应用后默认关闭，可手动恢复上次组合。模组页记录加载阶段，进入菜单后仍需在实际房间验证 QuickRestart。关闭 **允许加载 MOD** 或彻底退出后重新打开 Mod Lab，即可在独立容器中按原版启动。

首版是 Windows v0.115.0 的独立纹理覆盖。ZIP 根目录包含 `mod.json`，PNG 按原版的 `images/` 或 `animations/` 资源相对路径放置。每张 PNG 的宽高须与原版纹理一致。最多 32 张纹理，每边最多 4096 像素，ZIP 和纹理解码后的总量分别限制在 64 MiB。

```json
{
  "schema": 1,
  "id": "texture-probe",
  "name": "Texture probe",
  "gameVersion": "v0.115.0",
  "requires": []
}
```

导入会检查版本、依赖和纹理目标。启动时从已导入的 PNG 生成自己的纹理覆盖包，位于现有性能覆盖层之上。公开构建只包含启动器和合成探针。

### DLL Mod 预检

在 **模组 → 导入 MOD** 选择 ZIP。启动器根据包内文件选择安装方式，导入时检查包结构，启动时检查已选模组的依赖。首次启动 DLL 模组会自动验证解释器，成功后继续本次启动。原版和纯纹理模组无需验证。

BaseLib v3.4.10 与 QuickRestart 的 GitHub v1.2.1 发布包都引用 Harmony 2.4.2。后者的清单和程序集版本为 1.0.0，DLL 是纯托管 IL，但 PE 标记为 AMD64。可以用现有 .NET 9 工具链在本地生成该发布包的 AnyCPU 候选 DLL：

```sh
dotnet run --project JointProbe/MonoApi -- --quickrestart-anycpu /path/to/QuickRestart.dll /path/to/QuickRestart-AnyCPU.dll
```

转换要求作者发布包的原始 DLL，并写入新文件。它解决该包的架构标记。QuickRestart 2.0.0 另用源代码提交 `25b0ef2`、.NET 9 引用、v0.115.0 游戏程序集和 BaseLib v3.4.10 在本地编译。

### BaseLib 和 QuickRestart 实验启动

在 **模组 → 导入 MOD** 选择包含以下六个文件的组合包。每个 Mod 的清单、DLL 和 PCK 放在同一层。两个 PCK 应来自对应的 Mod 版本，当前接受未加密的 Godot 4.5 PCK v3。导入不运行 DLL。

```text
BaseLib/BaseLib.json
BaseLib/BaseLib.dll
BaseLib/BaseLib.pck
QuickRestart/QuickRestart.json
QuickRestart/QuickRestart.dll
QuickRestart/QuickRestart.pck
```

已核对的 DLL 是 BaseLib 3.4.10 发布 DLL（SHA-256 `584832b77ca07ddd103dddae0030faec793df8504c4c0e43932ead6210c91487`），以及上述 QuickRestart 2.0.0 本地编译 DLL（SHA-256 `6ceeb0e389c79b136c0fcdb188da16076a17af61f25319284765e3d3f24a84af`）。预检入口仍可检查其他候选版本。

将匹配的 `Airspire-Harmony.bin` 放入 Mod Lab 应用目录。在 **本地 Mod** 选择 **BaseLib 3.4.10 + QuickRestart 2.0.0**，返回首页启动游戏。原版 ModManager 会处理两份清单和资源，再依次初始化 BaseLib 和 QuickRestart。成功时 `Airspire-Code.txt` 应出现 `DLL MOD ready BaseLib targets=316 QuickRestart targets=4`。失败后重开应用，在「模组」页手动关闭模组。

M2.19.5 在 Mod Lab 的已校验副本中为 Harmony 生成的方法调整受保护成员的可见性，保留原版启动路径。更新游戏或 Mod 时需重新核对生成方法的成员引用和同程序集重写链。模型注册完成后应看到 `DLL MOD scroll setup complete`，随后检查 BaseLib 初始 315 个目标、模型初始化追加的 `NRewardButton._Ready` 和 QuickRestart 的 4 个目标。房间重载仍需单独实测。

M2.19.6 需替换旧的 `Airspire-Harmony.bin` 并重新验证，已导入的模组组合包可继续使用。桥接文件将 BaseLib 的处理器循环纳入批处理，按程序集发布每个方法的最后一次替换。探针检查同一次更新中的两种方法签名。查看 `Airspire-Code.txt` 中的 `DLL MOD phase=`，比较生成期间、批量提交前后及菜单预加载前的耗时、托管内存、进程占用和剩余内存。`generated` 统计生成程序集，`redirects` 统计提交的重定向，`updates` 是三个程序集的累计元数据更新次数（含注册检查）。这些数字与最终按所有者核验的目标数含义不同。

Windows 已用真实 DLL 和合成 PCK 验证原版 ModManager 加载顺序、挂载与补丁数。对应 Mod 资源包、iOS 游戏内初始化和暂停菜单房间重载仍待真机验证。

### Harmony 解释器探针

M2.19.4 修复 Build 19.1 发现的重复查询问题。固定的 Mono 9.0.15 iOS ARM64 组件在首次判断后仍保留可修改状态，后续查询却返回零。仅 Mod Lab 在临时 obj 目录中生成修正副本，首次判断和禁用状态均保留。构建时检查原库摘要、指令、输出摘要及最终宿主。SDK 或运行时更新后须重新核对实现。参见 [Mono 的状态判断](https://github.com/dotnet/runtime/blob/v9.0.15/src/mono/mono/component/hot_reload.c#L317-L332)。

真机验证时，检查 HARMONY native 的 enabled 和 repeat 是否均为 True，再检查 HARMONY runtime 的 supported。探针在加载 Harmony 前对内置测试程序集提交纯 IL 更新，必须实际读到 3 → 5。随后验证方法转发 7 → 11，最后验证 Harmony、跨线程可见性和场景后缀。仅全部通过才记录本构建的验证结果。

M2.19.3 仅在通用 Mod Lab 主程序中直接链接原生构造函数，在进入 main 前设置更新环境。固定的 iOS SDK 已按解释器配置选择组件。在裁剪和 AOT 编译前核对完整静态库，同路径去重，遇到已知占位库时改用同目录的完整库。不同路径冲突或库缺失会提前报 ASP1901，初始化文件缺失报 ASP1902。链接日志应包含 `AIRSPIRE LINK hot_reload=full`，组包前再检查宿主中的初始化标记及运行时代码特征。普通通用版和 iPad 专版保持原行为。

Build 17.1 实机已确认 config=True、debug=True、supported=False。新版另看 Airspire-Code.txt 的 HARMONY native 行。premain=ready 表示原生构造函数成功写入环境，component=True 表示 Mono 报告组件可用，enabled=True 表示运行时允许更新。query=unavailable 只表示当前 CoreLib 不提供预期的内部诊断入口。最终仍以公开 API 和合成测试为准。先检查合成程序集的直接替换 7 → 11，再检查 Harmony 6 → 18 → 24、后台线程和场景后缀。

Build 16.1 的 Release 宿主关闭了元数据更新。重复复制 Harmony 文件无法修复该构建。后续 Mod Lab 构建显式启用 MetadataUpdaterSupport，通过固定版本的 iOS SDK 在原生启动时设置 DOTNET_MODIFIABLE_ASSEMBLIES，并在打包时检查 runtimeconfig.bin。普通通用版和 iPad 专版不启用此项。

验证前先关闭所有模组。若未通过，查看 Airspire-Code.txt 中的 HARMONY runtime 行，记录 config、debug、supported、compiled 和后续报错。配置正确时应看到 config=True、debug=True、supported=True、compiled=False，仍需合成补丁验证通过。验证通过后从应用切换器彻底关闭再打开，确认模组页显示当前构建和系统已通过验证，再勾选 DLL 组合。仅因运行时能力不足而中止的检查不会占用原版启动机会。

### M2.19.7 存档与重载回归

沿用 M2.19.6 的桥接文件和组合包。修改热更新标志时，程序集的调试属性应使用独立的元数据值。原有共享值还用于四个存档属性，必须保持为 `SaveIfNotTypeDefault`。Mod Lab 会在加载时检查这些属性，成功时写入 `DLL MOD save conditions verified 4/4`。

1. 使用独立 Mod 测试档，打开设置中的 BaseLib 配置页并返回。检查没有字段访问异常。
2. 用铁甲战士开局，进入起始事件和第一场战斗。确认保存本局成功，日志没有 `Invalid condition passed!`。
3. 在可重载的单人战斗中改变生命值，打开暂停菜单，使用 QuickRestart 按钮。检查坐标、房间和生命值是否恢复到进入战斗时的状态。
4. 重开应用，关闭模组，确认原版入口仍可用。无需删除原有存档。

### M2.19.8 单人重载、独立选择和性能对照

参考 Android [暂停菜单重载](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/QuickRestartPatches.cs)与[延迟队列](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/DeferredModPatchQueue.cs)的设计。iOS 通过暂停菜单节点接入游戏自身的存档接口，内置功能不依赖 Harmony。

- 设置 → 操作 → 内置快速重启默认开启。只在单人可续档的暂停菜单中提供，读取本局最近自动存档，放弃保存点之后的操作。开启外部 QuickRestart 时只使用外部按钮。
- 使用原组合 ZIP，两个 DLL 仍在导入时一起校验。新构建首次启动 DLL 时自动验证 Harmony。选择 QuickRestart 会勾选 BaseLib，取消 BaseLib 会取消 QuickRestart。开关即时保存，重开恢复上次选择。关闭后也会保持关闭。
- 模型就绪后按顺序执行 BaseLib 滚动选择初始化和已登记的暂停菜单方法替换。重复方法保留最后一次替换。队列异常或缺少预期目标会阻止进入游戏。日志应出现一次 `DLL MOD deferred complete`，BaseLib 单开预期为 316 和 0，组合预期为 316 和 4。第三方 DLL 的支持范围见下节。
- 设置 → 系统 → 记录帧率与性能默认关闭，可与右上角 HUD 独立使用。两个新开关均可存入启动预设。保持画质和帧率上限一致，分三次冷启动，关闭纹理模组，分别选择关闭、仅 BaseLib、完整组合。比较相同战斗的多个稳定窗口，并验证重载前后的房间坐标与血量。
- 在日志查看器「帧率与性能」或导出的 `boot.tsv` 查看 `frames`。每约 5 秒记录主循环帧间隔，切换战斗状态或挂起时提前结算，排除后台时间。比较 `combat=True` 的完整窗口。P95/P99、最大间隔单位为微秒，`slow50` 为至少 50 毫秒的帧数，GC 各代计数是窗口增量，内存单位为字节。该采样不测 GPU 呈现时间，不能直接推断单个补丁耗时。



### M2.19.9 通用 DLL 试验与 BaseLib 批量初始化

参考 Android 的 [Harmony 初始化](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/HarmonyAndroidCompat.cs)、[原版加载器接入](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/ModLoaderPatches.cs) 和 [纯 IL 映像检查](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/CoreClrModImages.cs)。iOS 保留 Mono 解释器和原有 Harmony 探针。仅在本次启动副本中调整满足限制的无签名纯 IL x64 DLL 的架构标记。原生 x64 代码无法通过此方式运行。

1. 准备好对应的 Harmony 桥接文件。原组合包和 Harmony 输入格式不变。
2. 打开「模组」→「导入 MOD」。每包包含同名的 `Example.json`、`Example.dll`，按清单可附 `Example.pck`，放在根目录或同一层子目录。清单 id 和程序集名都须为 `Example`。导入只读取文件和元数据。第三方 DLL 在启用后拥有应用权限，可能修改或删除存档。请先导出存档，只使用可信代码。
3. 勾选需要的模组及依赖，返回首页启动游戏。依赖 BaseLib 时一并勾选原组合包中的 BaseLib。最多同时选择 8 个额外 DLL，单 DLL 上限 12 MiB，额外 DLL 与 PCK 合计上限 64 MiB。启动时再次校验 ZIP 摘要、依赖顺序及资源冲突。重开恢复已保存的组合。
4. 优先测试针对当前游戏版本的工具类 Mod。暂不保证自定义角色、额外 Godot 脚本、泛型方法、跨第三方程序集补丁可用。单包多 DLL、原生插件和自带 Harmony 不支持。原版加载器报告错误或组合包缺少预期补丁时中止启动。

仅合并已核对的 BaseLib 3.4.10 序列化与章节补丁，顺序变化时立即提交已收集的方法。记录 `DLL MOD phase` 中的累计时间、更新次数、重定向数和内存。选择「性能诊断」预设同时记录帧率，导出日志后查看 `boot.tsv` 的 `harmony` 和 `frames`。在同一设备、相同预热缓存和画质下对照关闭 Mod、单开 BaseLib、组合包三次启动，分别检查首个房间、快速重启、同一战斗持续帧率和内存警告。桌面测试的更新次数不代表 iOS 实测性能。

### M2.19.10 BaseLib 启动加速

「设置 → 系统 → BaseLib 启动加速」默认开启，可随启动预设保存。仅适用于已验证的 BaseLib 3.4.10 单开或搭配 QuickRestart 2.0.0。额外选中其他 DLL 时使用原流程。关闭开关可在同一构建中恢复 r29 的校验时序和属性扫描，无需更换组合包或 Harmony 输入。

- 将目标程序集的首次元数据更新校验放在 Godot 脚本注册之后、游戏节点实例化之前。校验失败则中止启动。Harmony 探针、最终补丁计数和存档条件检查继续执行。
- 用已核对的 v0.115.0 程序集元数据筛选可能带存档标记的属性名。保留同名、继承、外部程序集属性的原版判断，继续由游戏决定序列化顺序和 ID。只在启动期间使用，元数据不匹配或已有自定义判断时沿用原逻辑。
- 保持相同的画质、缓存和 Mod 选择，分别开启和关闭加速冷启动。比较 `boot.tsv` 中的 `scripts-staged`、`scripts-ready`、`metadata-ready`、`saved-scan`、`index-ready`、`root-added` 及进菜单总耗时。关闭时没有延后校验和扫描起点记录。`Airspire-Code.txt` 中 `sampledThreadBytes` 是本线程从首个属性到最近一次 4096 项采样点的累计托管分配，不代表进程峰值。验证首房间、保存后继续和重载，再检查系统内存警告。

### Harmony 探针

Mod Lab 可以独立测试 Harmony 的方法替换。提取 [Lib.Harmony 2.4.2](https://www.nuget.org/packages/Lib.Harmony/2.4.2) 的 `lib/net9.0/0Harmony.dll`，用本地工具生成探针输入：

```sh
dotnet run --project JointProbe/MonoApi -- --harmony-update /path/to/0Harmony.dll /path/to/Airspire-Harmony.bin
```

将当前源码生成的输出放入同版本 Mod Lab 的应用目录，在「模组」统一导入纹理、第三方 DLL 或 BaseLib + QuickRestart 组合包。首次启用 DLL 并启动游戏时自动验证。探针验证 Mono 元数据更新、生成的补丁能否解析隔离程序集，以及依次应用后缀和前缀后返回值能否从 `6` 改为 `18`、`24`。它会在后台线程再次读取补丁结果，并通过 `PackedScene.Instantiate` 的编译期入口替换合成场景的根节点，撤回补丁后再检查原节点。结果写入 `Airspire-Code.txt`。通过记录只供同构建和同系统版本使用。成功并清理探针补丁后直接继续启动。合成补丁测试中途出错时需重新打开 Mod Lab。

探针只登记自制程序集为元数据更新目标。方法替换和 Harmony 改写沿用上游的 MIT 许可。[上游实现](https://github.com/MikeMikerson/sts2-ios-launcher-public/tree/1213253b8862d4c7b220351d63b2dc0f2a7ef601) · [许可](ModInterop/LICENSE)

Mod Lab 在构建时为 `PackedScene.Instantiate` 加入后缀入口。Harmony 只将宿主指定的后缀交给这个入口，共享 GodotSharp 继续使用原生实例化调用。Windows .NET 9 验证 BaseLib v3.4.10 的 289 项批量补丁全部成功，并经 BaseLib 节点工厂将合成场景根节点从 `Control` 转换成 `Label`。QuickRestart 2.0.0 登记了 4 个补丁目标。此前使用原版 Harmony 单独调用其重载方法时，独立测试档恢复至同一战斗坐标，血量从 73 恢复至 80。无界面测试在重载断言通过后报告了退出异常，暂停菜单按钮和持续游玩仍待验证。

## 启动配置

在首页点 **Presets**，选中配置可预览分阶段预加载、并发、特效预热和 Perf HUD，点 **Use selected** 启用。**Default** 使用现有默认选项。**Diagnostics** 开启 Perf HUD 并关闭全量特效预热。选中的配置会写入本机，重开启动器后自动恢复。

在 **设置 → 系统** 调整启动开关，再在 **启动预设** 输入配置名，点 **另存为新预设**。后续调整可通过 **保存到当前预设** 保存在自定义预设中。配置保存预载开关和 1／2 路并发、特效预热、菜单粒子和背景、菜单绘制暂停及 Perf HUD。临时改动会立即用于本次启动，保存后可在下次复用。同一份游戏文件和存档可以配合多套配置使用。

**启动预设**也保存游戏布局、画质、触控辅助和读牌字号。iPad 可选自适应、4∶3 和 16∶9，固定比例会保留完整画面，必要时留边。**均衡**使用现有视口渲染，**原生清晰**按窗口像素绘制 2D 内容。

开启**触控辅助**后，在战斗中点**查看手牌**，选择一张牌可阅读支持纵向滚动的说明。读牌字号可在启动预设中选 100%、120% 或 140%。拖牌时可以点**取消出牌**，手指在出牌区外释放或在拖选目标时没有选中目标也可取消。有效目标由游戏原有逻辑处理。

触控辅助在奖励选牌、单卡选择和商店购买遗物时提供二次确认。先点卡牌或遗物高亮，再点右侧游戏自带的 **✓** 领取或购买。可以直接改选，点空白处取消。确认前会再次检查当前界面、选中对象和库存，购买继续使用游戏原有的价格和扣款规则。

新增二次确认时优先使用游戏自带的控件。参考 Android [选牌](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/MobileSelectionConfirmationPatches.cs)和[商店](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/MerchantSelectionConfirmationPatches.cs)，从本机游戏包加载 `NConfirmButton`，复用其定位、动画和释放信号。日志出现 `TOUCH CONFIRM native ready` 表示原生按钮已创建。若加载失败，保留文字按钮作为后备，并记录 `TOUCH CONFIRM native fallback`。

**启动与诊断 → 导出日志**可以在系统「文件」中选择保存位置。ZIP 提取启动、预加载、内存和长帧的技术记录，时间改为相对毫秒。原始日志、路径、存档、会话名称和错误堆栈保存在本机。

## M2.10 启动诊断

`Staged preload` 默认开启。`1 request` 和 `2 requests` 选择普通资源队列的在途请求上限，默认 2。特效保留游戏原有队列。关闭预载开关可以对照后续按需加载。

本地生成的纹理覆盖包和场景覆盖包各自校验并复用。`OVERLAY` 记录缓存命中、重建和耗时，`PRELOAD QUEUE` 记录在主循环上观测到的会话排队、开始、进度、结束和内存，`WARM` 记录预热批次耗时。公开 CI 只使用合成输入，设备日志和本地派生覆盖包请保存在本机。

## M2.10.1 测试版退出

iOS 原版主菜单退出仍执行原确认、保存与缓存清理流程。经过版本核验的内存副本把最终退出请求交给启动器，启动器在下一帧确认未记录保存错误后结束测试进程。`QUIT` 日志记录请求、保存流程返回、因保存错误取消及进程退出。此行为用于侧载实机测试。

## M2.11 续档预载优先级

收到原版继续游戏信号或观测到角色加载会话排队时，等待或活跃的后台 `Common` 会话让出尚未发出的普通资源与特效请求。已经发出的请求和待收尾资源由游戏正常完成，原有会话仍按自身流程结束。原版角色加载保留角色和 Common 两组资源的完整并集、回收和完成等待，角色资源排在前面。`PRELOAD PRIORITY` 记录触发原因、让出的数量及在途状态。内存警告后的按需加载回退仍生效。

## M2.12 启动校验与长帧诊断

游戏文件仍按固定大小和完整 SHA-256 校验，读取在后台连续执行并支持取消。文件校验耗时记录在 `Airspire-Input.txt` 和启动日志，当前进程完成校验后挂载资源包。主菜单有可续档时，首次后台 Common 会话提前让出未发请求，继续由原版前景加载处理所需资源。长帧日志增加楼层、可用内存以及最近未缓存资源和时间间隔。

## M2.12.1 性能调试显示

启动器的 `Perf HUD` 默认关闭。启动前开启后，游戏右上角每 250 毫秒显示当前进程可用内存（MiB）与 Godot 帧率（FPS），暂停和场景切换时仍保留，不拦截游戏触控。内存计数不可用时显示 `n/a`。

## M2.19.11–12 长局诊断与回退

在「设置 → 系统」中调整开关，保存为自定义启动预设。实验性的命中火花复用默认关闭。一次安装可分别验证以下路径。

- 房间内存管理默认开启。以当前进程余量 350、200、100、50 MiB 分级，恢复时保留 32 MiB 缓冲。低于 200 MiB 后本进程后续预加载改为按需。关闭此项仍保留系统告警保护。只有采到非战斗、动作队列空闲且过场进行中的换房窗口，才会尝试优化回收。短过场可能跳过。检查 `ROOM` 的 `before-gc`、`settled` 和 `major` 确认是否实际回收。旧房间的弱引用计数只用于观察。
- 扩展 ASTC 默认开启。有编码器时，纹理覆盖从 291 张增加到 367 张。新增图片保留原始尺寸。切换该项会重建覆盖缓存，首次准备时间应与缓存命中分开比较。检查怪物、房间、特效和先古卡图。
- 「复用战斗命中火花」仅限 Mod Lab。启用额外 DLL 或纹理 Mod 时自动跳过。仅复用原版播放完成的命中火花，每个房间最多保留 8 个，余量下降时减到 2 个或清空。检查 `VFX spark stored` 和 `reused`，并在粒子播放期间快速重启，确认下一场无残影。
- 开启帧性能记录，用同一存档、角色、模组组合和帧率上限做对照。检查 `PERF mainAllocated` 的窗口分配量、`PATCH BaseLib.SceneConversion` 的主线程耗时、快速重启前后和长局末段的内存余量。此计时只覆盖场景转换回调。诊断 ZIP 仅导出允许的测量字段。


## M2.19.13 第三方 DLL 与 Harmony

在 v0.115.0 上，生成的 Harmony 方法可独立使用已核对的公共访问修正。BaseLib 和 QuickRestart 各自需要的额外字段只在选中对应模组时处理。关闭「设置 → 系统 → DLL 模组启动加速」仍保留访问修正。新开关默认开启，旧预设沿用原 BaseLib 加速开关。

仅当额外 DLL 为已核对哈希的 BonModConfig 0.1.6 和 FreeLoadout 0.15.1 且顺序匹配时，合并三段连续初始化补丁。顺序中断就提交已排队的更新，余下改为同步处理。其他版本沿用同步路径。哈希匹配仅用于选择优化，不代表模组来源可信。

实机回归时先只开上述两个模组，冷启动后打开设置、查看百科卡牌，单人选角点确认，进入首房并打开控制台。检查日志中的 `compact=True`、`settings=True`、`clone=True` 和 `phase=verified`。若出现 `PATCH access`，保留启动和代码日志。可关闭加速后重启同一安装包对照，比较 `updates`、`deltaBytes` 和各阶段耗时。


## M2.19.14 卡牌材质与战斗回归

v0.115.0 的 iOS 解释器启动时校验内存副本，刷新卡牌时重新向游戏缓存获取当前分支的模糊或遮罩材质。原版和 Mod Lab 均生效。启动日志应有「CARD material cache refresh verified 4/4」。保持游戏原有抽牌、眩晕及回合处理。检测到游戏明确报告回合循环终止时显示提示，等待玩家手动恢复，不自动补抽或跳过回合。

- 使用与 r31 相同的模组组合检查设置、百科、单人开局。已核对的 FreeLoadout 版本应显示「MODEL REGISTERED 1888/1888」。不要混用不同模组组合的存档。
- 进入仪式鹿战斗，检查眩晕后下一次抽牌、出牌及结束回合。内置快速重启清理旧房间后，若余量低于 100 MiB 且冷却已结束，申请一次非阻塞优化回收。观察 before-cleanup、after-cleanup、before-gc、completed 和 settled，回收请求不保证系统立即释放内存。
- 进入第二章，确认地图能选择首房并完成进房。MAP 记录采样时的地图打开、可移动、移动中状态和当前坐标，短暂变化可能落在采样间隔内。若再次卡住，保留 COMBAT、MAP、ROOM 和 PATCH access 附近的日志。

## M2.19.15–18 · 第三方 DLL 模组

在 iOS Mod Lab 的「本地模组」中选择「导入 Mod ZIP」。普通 ZIP 可含最多 8 个模组，每个模组应有独立目录、声明 ID 和载荷的清单及同名 DLL。PCK 可用同目录的 `pck_name` 别名。外包装目录可嵌套，文件必须明确归属于某个模组。旧组合包通过同一入口导入 BaseLib。

单模组保留原 ZIP。多模组先整体检查路径，再按目录分别打包，全部通过后入库，默认关闭。每个原包最多 128 个条目、64 MiB。配置、翻译、许可等附加资源合计最多 16 MiB。点击模组名称可查看摘要前八位。更新后旧版仍可选，切换后立即更新选择。回退需要选择旧版，配置会沿用用户修改，未改动的默认值随包更新。移除单个版本只删除对应 ZIP，保留配置、存档与其他版本。请勿在来源不明的同 ID 包之间共享配置。

点击「启动游戏」时自动检查所选依赖、程序集版本和 PCK 冲突，通过后继续启动。预检通过只表示可尝试加载，仍需验证实际 API、Harmony、网络权限与玩法。导入本地代码前请确认来源，DLL 具有应用权限。

模型发现只读取类型信息。游戏仍负责实例化和分配模型 ID。注册后核对实际类型，发现缺失或冲突时停止启动。保留原版启动路径及独立 Mod 存档。


## Mod Lab 运行库和依赖兼容性

对照安卓 [CoreClrModImages](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/CoreClrModImages.cs) 的做法，保留游戏扫描、初始化顺序和程序集身份。iOS 只调整当前启动副本。导入和预检只读取元数据，不执行用户 DLL。

- 模组可在清单目录、`lib/`、`libs/` 或 `shared/` 携带最多 8 个托管依赖，合计上限 16 MiB。沿程序集引用检查间接依赖、版本和文件名。禁止覆盖游戏、Godot、Harmony 和框架程序集。
- 预检分别计算各包的依赖。启动时在同一个游戏加载上下文预载，避免跨上下文的类型不一致。同名同内容复用，同名不同内容拒绝共同启用。不提供进程隔离或同名多版本并行加载。按字符串动态查找且未被引用的 DLL 仍不支持。
- JmcModLib 1.10.0 只对匹配的引导器、运行库、配置入口及 Newtonsoft.Json 组合加载实际运行库。桌面引导器、构建脚本和项目源码留在 ZIP 内。Windows 注册表调用仅在核对过的版本中视为平台可选项。没有移植桌面原生接口。
- QuickSL 1.9.0 仅对已核对摘要的 DLL 在内存中调整 7 个 .NET 10 框架引用。其余较新版本仍按运行库要求拦截。原包不变。选中 QuickSL 后关闭内置重启，不能同时选 QuickRestart。
- 安装新构建后首次启动 DLL 模组时自动验证 Harmony。导入原组合包，先仅选择 JmcModLib 和 QuickSL，返回首页启动游戏。单人首场战斗中检查暂停菜单、重载后房间和生命值。多人需另测两端同版、主机重载、客户端恢复和断线重连。桌面单人测试不覆盖 iOS Mono 的动态类型生成。

### M2.19.36～39 · .NET 9 实机基线

默认继续使用通用 Mod Lab 和 .NET 9。沿用现有存档，升级后首次启动 DLL 模组时自动验证 Harmony。无需清理 `user://mods`。

- **存档** 允许同级的普通 `mods` 目录。存档操作只处理 `default`，不遍历或导入该目录。仍拒绝同名文件和链接。DLL 仍须经过显式选择、校验及暂存。
- **运行库** 保留集合通知、组件模型和序列化实现。验包检查 ObjectModel 的关键名称，选择组合时检查主 DLL 和私有依赖直接引用的框架类型及转发项。启动再实测集合事件和属性事件，并在运行已核对的 JmcModLib 之前解析持久化字段。静态检查不能覆盖所有动态调用。
- **失败处理** 记录私有依赖和类型发现失败的所属模组。识别 AttributeRouter 报错，模型和场景的延迟补丁执行前检查原版加载结果。组内初始化不完整时中止启动，重开后再调整选择。不会在同一进程卸载已执行的 DLL 或自动换用其他组合。
- **基准** Boot 和 Code 日志的 `RUNTIME` 三次采样覆盖宿主依赖检查开始、准备完成和进入菜单，毫秒数从第一次采样开始累计。包含运行库版本、动态编译与元数据更新标志、DLL 数量、托管堆、进程占用及可用字节。补丁阶段沿用独立的 `DLL MOD phase` 计时，`initialized` 表示原版加载名单已经核对，`verified` 表示补丁检查通过。能力标志不能替代 Harmony 实测。

同一设备、游戏版本、预设和缓存状态下，依次记录关闭 DLL、仅 JmcModLib 与 QuickSL、再加 LAN Connect 三组结果。启动到菜单后进入战斗，使用 QuickSL 检查重载后的坐标和生命值。重开应用验证存档仍可用。多人场景另验双方同版、建房、加入、房间同步和断线恢复。比较两代宿主时分别记录首次启动与缓存命中，不混用桌面与 iOS 数字。

### M2.19.40～43 · 联机验收

- 本地补包命令可追加 `--lan-test`。仅限 Mod Lab，生成允许整个应用使用 HTTP 的测试副本。大厅发现可能返回动态地址。该设置也影响其他模组，明文流量可被读取或篡改。仅在可信测试环境使用，普通补包不加此选项。公开构建保持系统默认策略。此选项不关闭 HTTPS 证书校验。
- 游戏启动时再次校验导入的 `Game/release_info.json`。在加载 DLL 模组前补齐原版 ReleaseInfo 和 SemVer，并核对版本、提交和程序集哈希。若原版已经读取版本，保留原值并核对。日志中的 `GAME shared API` 是程序集版本，联机版本请看 `RELEASE`。
- 同时使用两个以上 DLL 且启用房间内存管理时，可用空间低于 256 MiB 暂停额外图集准备。菜单仍低于阈值时改用按需加载并请求一次回收。房间过渡在压力等级 2 起提前回收，仍要求战斗未开始、动作队列空闲和转场有效。记录 `ROOM menu-demand`、房间压力和帧时间，比较相同存档与配置。
- 双端先使用相同游戏版本、LAN Connect 版本和大厅，仅启用 LAN Connect。重新建房，检查另一端加入、角色选择和首房同步，再加入其他模组。查看诊断的模组页与错误页，`LAN event` 只对已有日志分类，区分网络策略、TLS、超时、聊天协议、版本和模组冲突。没有拒绝原因时仍需对端日志。不要通过修改版本或跳过协议检查来强制加入。

### M2.19.54～59 第三章与长战斗

参考 [Sts2MobileLauncher 的 port-mod](https://github.com/ModinMobileSTS/Sts2MobileLauncher) 中的 RunEntryCollection、AndroidAssetCacheLifecyclePatches、CombatBackgroundPatches 和 DisplaySettingsPatches。iOS 使用现有 Mono 回收接口，不依赖安卓专用运行库。新增回收路径需要开启「房间内存管理」并选择至少两个 DLL 模组。

| 阶段 | 触发条件和行为 |
|---|---|
| 54 | RoomExited 只通知主线程。接下来 3.5 秒内复查离房空档，另在地图可操作且没有旅行或触摸时检查一次。保留原转场判断，回收共用冷却时间。 |
| 55 | 战斗中余量低于 112 MiB 且托管堆增长至少 16 MiB 时，连续两次确认玩家操作阶段、队列空闲、无选牌和触摸，再请求非压缩回收。低于 48 MiB 时增长门槛改为 6 MiB。Mono 仍可能暂停。 |
| 56 | 仅对已核验的 v0.115.0 内存镜像保护 ShaderMaterial，缓存仍然移除条目，普通资源继续帧末释放。返回主菜单清理房间观察状态。 |
| 57 | 低预算设备从第三章起，在地图、事件或切房空闲期且余量在 48 到 240 MiB 之间时，将渲染宽度上限从 1440 调至 1152，回到主菜单恢复。逻辑坐标不变。「原生清晰」跳过降采样。 |
| 58 | 缓存观察器反射信息，复用相同状态的日志文本。开启帧记录时，ROOM allocation 分开记录主线程和观察器的分配字节。 |
| 59 | ROOM request 记录触发原因和请求耗时，ROOM recovery 记录约两秒后的大回收次数与内存变化。变化包含同期场景加载和其他分配。menu_report.py 的 acts 按章节汇总，纹理计数溢出时记录 -1。 |

实机复测使用与 r39 相同的三个模组，优先从第三章续档。观察地图点击位置、战斗背景和特效、长战斗出牌、QuickSL 重载、主客机同步及回到菜单后的清晰度。比较最低剩余内存、长帧、主线程分配和大回收次数。桌面无头验证能检查材质释放分支、序列化和房间重载，无法验证 iOS 的 Metal 峰值、Mono 暂停或真实双机联机。桌面环境仍有 LAN 聊天浮层尺寸异常、音频库缺失和退出时资源残留提示。

### M2.19.49～53 联机首房与地图内存

参考 [Sts2MobileLauncher 的 port-mod](https://github.com/ModinMobileSTS/Sts2MobileLauncher) 中的 StartupMemory、DisplaySettingsPatches 和 RunEntryCollection。iOS 采用原字库按需生成字形、缩小渲染目标及空闲期回收，不调用 Android 的页回收接口。

| 阶段 | 行为与回退 |
| --- | --- |
| M2.19.49 | 每秒记录进程驻留、内部、外部及压缩内存。与 Metal、音频和托管堆存在重叠，不能直接相加。menu_report.py 按启动时间匹配会话，将地图、房间等阶段对齐到一秒内的设备采样。 |
| M2.19.50 | 在已验证摘要和加载顺序的 JmcModLib、QuickSL 组合中，允许同时加载 LAN Connect。PatchAll 作用域内最多合并 12 个游戏方法。泛型、独立协议补丁及游戏过程中的替换沿用原路径。关闭「DLL 模组启动加速」可回退。 |
| M2.19.51 | 场景补丁回放完成后释放初始化回调、查找表和队列多余容量，保留后续补丁需要的原方法和元数据。 |
| M2.19.52 | 在预算受限时保留按需加载，避免把节省的空间重新用于批量预热。事件房间余量低于 96 MiB、托管堆增长至少 8 MiB 且战斗与动作队列空闲时可请求回收，两次事件请求至少间隔 20 秒。 |
| M2.19.53 | 中文启动器且无纹理模组时，尝试用游戏自带的两份简体中文字体轮廓生成字形。跳过已缓存字体。横屏 Viewport 的渲染目标宽度上限为 1440，保持原画面比例和逻辑输入坐标。「原生清晰」跳过降采样。 |

预算限制由启动时进程占用与可用额度之和判定，上限为 2304 MiB。仅在开启「房间内存管理」且至少选择两个 DLL 模组时启用。关掉该选项可回退字体、渲染和房间回收策略。首次显示新字形可能有额外开销。

实机验收沿用相同存档和模组组合，依次检查中文、远端加入、先古奖励、打开地图、点击地图节点、首战和 QuickSL。记录 FONT dynamic、FONT shared、TARGET 以及地图打开时的剩余内存。用下列命令分析同一台设备的最新一轮日志。

```sh
python -m JointProbe.menu_report Airspire-Boot.txt Airspire-Memory.txt
```

### M2.19.44～48 多模组与联机首房

与 M2.19.40～43 共用一次通用 Mod Lab 构建。参考 [Sts2MobileLauncher](https://github.com/ModinMobileSTS/Sts2MobileLauncher) 的 port-mod 中 PlatformPatches、StartupMemory 和 RunEntryCollection，保留游戏对场景和资源的所有权。

- M2.19.44 在快速初始化下为已核对摘要的 JmcModLib、QuickSL、LAN Connect 开启存档属性候选筛选。保留原有补丁顺序与依赖检查。摘要未知或指定手动规则时回到完整扫描。
- M2.19.45 复用场景观察器，在大厅、远端加入与开局记录预算。启用房间内存管理且选择至少两个 DLL 模组时生效。节点回调只标记阶段，采样时检查战斗、队列与转场状态。
- M2.19.46 进入第零层或地图时复查。两秒内有安全窗口且余量低于 200 MiB 才请求回收。与转场共享冷却，冷却中低于 100 MiB 可单独请求 Darwin 分配器归还闲置页。分配器请求至少间隔三秒，缺少符号时记录 reported=-1。以实际进程占用和剩余预算判断效果。
- M2.19.47 对已核验的 v0.115.0 解释器镜像跳过桌面 DXGI 信息采集。只改内存中的方法体。
- M2.19.48 查看日志中的 ROOM entry、ROOM trim 与 DLL MOD phase。阶段仅记录固定标签，节点进入树不代表房间已完成加载。

实机复测沿用 r37 的三模组、同一主客机和游戏版本。先确认版本显示和入厅，再由另一端加入，进入先古事件、选完奖励、打首战并验证 QuickSL。对照 peer、floor0、ancient、combat 的余量与 ROOM phase=entered。若退出，保留同一时段的 Boot、Code、Memory 和系统 .ips。单凭最后一条日志无法判断是否被系统终止。

### .NET 10 迁移评估

当前保留 SDK 9.0.313 和 iOS 工作负载清单 26.2.9008。[微软 iOS 构建属性](https://learn.microsoft.com/dotnet/ios/building-apps/build-properties)和[移动运行时说明](https://learn.microsoft.com/en-us/dotnet/maui/deployment/runtimes-compilation?view=net-maui-10.0)表明 .NET 10 仍可使用 Mono 解释器。迁移在架构上可行，尚未验证 .NET 10 的 iOS 构建和设备行为。

1. 单独验证匹配 Xcode 的 SDK、工作负载与目标框架。同步检查公开工作流、两个构建脚本、项目条件、产物目录和缓存键，保留 .NET 9 回退路径。
2. 先用原生 .NET 10 Mono 组件跑最小解释器探针。当前 `ModInterop/mono_update.py` 绑定 Mono 9.0.15 的原生归档摘要和指令位置，严禁跨版本复用。重新检查 `ModLabStartup.targets` 的完整 Hot Reload 组件、初始化时机和裁剪结果。
3. 真机分别验证重复元数据查询、泛型分派、撤销、GodotSharp 身份、反射生成代码和网络序列化。切换到 .NET 10 时撤掉 QuickSL 的降版适配，直接测试原始引用。最后跑原版、已有模组、QuickSL 单人和双端回归，再决定是否更换默认宿主。

## M2.19.60–65 多模组性能回归

以 r42 同一设备、同一画质及 JmcModLib、QuickSL、LAN Connect 组合对照。参考 Sts2MobileLauncher 的 port-mod 中 RoomAssetPlan、RoomVisualWarmup、AndroidAssetCacheLifecyclePatches 与 ReplayBufferPatches。iOS 沿用 Mono 和 Godot 原有的补丁及资源生命周期。

- **60** 开启帧记录后，查看每个采样窗口最长的 ≥250 ms 帧、最近观测楼层、主线程分配量和 GC 次数。楼层和战斗状态按轮询更新，不能单凭同帧 GC 判定停顿原因。LOAD 计数汇总资源未命中和写入器扩容。
- **61** 内存受限的多模组配置启用分阶段预加载且无纹理模组时，在大厅、续档或地图空闲期间串行请求至多六项共用场景。可用余量低于 384 MiB 时不发新请求。余量下降 24 MiB、低于 288 MiB、收到系统内存警告、回菜单或到期时放开额外引用。已提交的请求仍需收尾。
- **62** 保留原生画质选项。预算模式下连续两个约两秒窗口低于 23 FPS 且余量低于 640 MiB，或后期地图等空闲点余量低于 384 MiB，可在安全窗口将渲染宽度上限调至 1152。余量不足 96 MiB 时不切换，回菜单复位。
- **63** 空闲且低于 256 MiB 时可请求 Darwin 分配器归还空闲页，额外请求间隔至少 15 秒。以实际进程占用和可用余量评估，分配器返回值不代表 Metal 释放量。
- **64** 仅尝试预留启用中的回放和校验写入器，原缓冲区须为空且恰为 1 KiB。不同写入器不共享数据，网络传输与其他临时写入器仍可能扩容。
- **65** 同一次初始化复用模组兼容性判断，在同一方法中去重反射解析，按元数据基线复用泛型分发所需的标记。保留原补丁时序。

一次真机回归中记录冷启动至菜单时间、联机进房及地图切换耗时、战斗窗口 FPS 和长帧、第三章最低可用余量。检查 TARGET、WARM、LOAD、LAN reserve 和 ROOM trim，确认回菜单恢复、重新进房及双方校验正常。桌面合成测试无法测定 iPad 的帧率和内存收益。

## M2.19.66–70 创意工坊兼容性

目标为 Windows v0.115.0 与通用 Mod Lab。每个下列原包单独导入，默认关闭。工坊 DLL 拥有应用权限，请只使用来源明确的模组。

- **66** CombatStats 0.9.7 的剪贴板实现带有 Windows 系统调用。兼容规则仅匹配核对过的 IL 文件，保留其平台判断，未给 iOS 增加 Windows 剪贴板支持。未知原生导入仍会被拒绝。
- **67** 独立视觉模组可使用清单和同目录的 Godot 4.5 PCK。要求明确声明有 PCK、无 DLL、无前置依赖且不改变玩法。按 64 KiB 分块写入，过滤项目设置、全局缓存和随包导出的脚本，保留场景映射与贴图。挂载顺序在性能覆盖层之后。仅用于可信资源，路径过滤不能保证场景安全。
- **68–69** RitsuLib 0.6.27 的原始 ZIP 需保留 variants 清单、compat、shared 和 assets.rpak。选用不高于游戏版本的最高兼容目标（本次为 0.114.0），验证并仅保留所需文件。由游戏发现 Runtime 中的初始化入口，保留转发程序集和共享库供依赖方使用。参考安卓 port-mod 的 RitsuLibCompatPatches，未照搬旧版测试方法补丁。桌面查看器未打包。其他版本仍需单独核对。
- **70** 本地回归覆盖三份原包导入、视觉资源挂载、重复导入以及与 JmcModLib、QuickSL、LAN Connect 的依赖解析和入口发现。公开测试只使用合成样本。Mod Lab 构建保留 FileSystem.Watcher、Channels、ZipFile 和互操作签名，供动态加载的 DLL 使用。

真机验收可复用同一 IPA。先验证伤害统计面板和静默猎手选角、战斗、商店及休息处，再启用 RitsuLib 检查日志中是否出现 DLL MOD RitsuLib initialized，最后加入原联机组合。导入成功或发现入口均不能证明 Harmony 补丁已经执行。

## M2.20 第一批 · 本地模组兼容与补丁压力测试

升级此版本必须替换应用目录中的 `Airspire-Harmony.bin`，旧版没有 BulkBoundary 回调。使用上文的 .NET 9 Harmony 2.4.2 重写命令生成，输出应为 2,331,648 字节，SHA-256 为 `26dd43c9ff06dc4f481c7389907d2ff140ee9f546845c001b356100de4099506`。原模组 ZIP 和存档可以保留。

托管依赖在当前模组工作目录按相对路径存放，并按引用关系预加载。共享游戏加载上下文中，同名同内容的依赖只加载一次，Location 指向首个提供者。同名不同内容会在执行前报告冲突，不提供多版本隔离。能力报告来自元数据引用计数，不能证明这些 API 一定会被调用或能正常运行。

加速模式只在初始化期间合并同一多目标补丁类、单一所有者、同一游戏程序集的普通非泛型方法，每批至多 16 项。多个所有者、转译器、清理回调和未经核对的 Prepare 等走原路径。离开 BulkPatch 时同步提交剩余方法。关闭模组启动加速可对照测试。已提交的重定向在后续补丁失败时不会自动撤销，失败后重开应用再切换配置。

在仓库根目录运行以下离线检查。第一项使用合成数据。第二项只读取本机提供的实际包，验证依赖、工作目录和资源写入，不执行模组入口。第三项在两个独立的 .NET 9 桌面进程中对比 385 个合成方法，需要提供本地重写的 Harmony 和 GodotSharp。

```text
dotnet run --project JointProbe/Regression -c Release
dotnet run --project JointProbe/Regression -c Release -- --local DOCUMENTS BUNDLE MOD1.zip MOD2.zip
python JointProbe/Regression/bulk_pressure.py Airspire-Harmony.bin GodotSharp.dll
```

DOCUMENTS 指含游戏 DLL、AirspireDeps.zip 和新桥接的本地目录，BUNDLE 指解包后的宿主程序集目录。私有输入和输出请留在仓库之外。实机对比相同组合、画质和缓存下的 `DLL MOD phase=`，查看 `bulkSaved`、`updates`、`deltaBytes`、`peakBytes` 和 `minAvailableBytes`。峰值和低水位只覆盖采样时刻。桌面进程私有内存与 iOS 进程内存口径不同。

## M2.20.7a～7e 和静态 IL 原型

沿用 M2.20 第一批的 Harmony 桥接。低内存设备启用房间内存管理后，单个 DLL 也可触发按需字体、渲染预算和战斗空闲回收。空闲地图等安全窗口在第一章余量低于 200 MiB 时也可降低渲染目标，余量低于 96 MiB 时避免新建表面。推测性房间预热要求开始时至少剩余 512 MiB。

只有经过核对的同步注册循环才可主动声明批次。自 M2.20.9 起，直接注册循环最多合并 32 个目标，普通批处理仍为 16 个。多所有者、泛型和网络序列化保留原路径。查看 `directSaved`、`directFallback`、`allocatedBytes` 和 `majorGC`，其中 allocatedBytes 为进程累计托管分配量。阶段采样有次数限制。

本地试验仅支持 RitsuLib 0.6.27 包内 compat/0.114.0 的运行库。保持原包安装，在应用文稿目录的 Airspire-Harmony.bin 旁放置本地生成的 Airspire-Ritsu.bin，开启模组启动加速并使用自动规则。该副本为静态和动态注册循环增加边界，记录初始化阶段，跳过四处针对 Harmony 自身的兼容补丁安装。检查日志中的 `RitsuLib woven startup`。缺失、校验失败、关闭加速或使用非自动规则时走原运行库。启动中途失败请退出进程再切换。不要提交或分发生成的副本。

```sh
dotnet run --project JointProbe/MonoApi -- --weave-startup STS2-RitsuLib.Runtime.dll Airspire-Ritsu.bin GAME_DLL_DIR BUNDLE HARMONY_DIR SHARED_DIR
python JointProbe/Regression/bulk_pressure.py Airspire-Harmony.bin GodotSharp.dll JointProbe/MonoApi/bin/Debug/net9.0/MonoApi.dll
```

第三个测试参数启用织入对照。直接写入目标方法的实验仅覆盖合成程序集内无分支、正常返回的整数方法。真实游戏继续走动态补丁路径，以保留所有者、顺序和卸载语义。

## M2.20.8～9d · iOS 注册适配与缓存

按 [v0.6.27 注册入口](https://github.com/BAKAOLC/STS2-RitsuLib/blob/v0.6.27/src/RitsuLibFramework.PatcherSetup.cs) 和 [泛型扩展方法](https://github.com/BAKAOLC/STS2-RitsuLib/blob/v0.6.27/src/Patching/Core/ModPatcherExtensions.cs) 核对调用顺序。参考安卓 port-mod 对可选目标的处理。只处理已固定摘要的本地运行库副本。按上一节命令重新生成并替换 Airspire-Ritsu.bin，继续使用 r45 桥接。检查日志中的 `profile=ios-v2`，旧副本将回退到原始运行库，可能重现 r46 内存耗尽。

- 在 655 处展开单补丁注册，保留目标发现、批次提交和外部模组的动态路径。保留所有者和卸载语义的职责仍在 Harmony。只在明确的注册边界中合并同一所有者的重定向，转译器仍按原顺序执行。
- 跳过 42 处可选性能注册，另跳过 Steam 输入与工坊回调、异常诊断和空钩子优化共 6 处。保留原版遍历、模型身份与卡牌语义。此模式可能失去部分桌面性能收益。未关闭整个框架的失败检查。
- 仅缓存目标发现结果和场景注册关系。应用版本、游戏与桥接内容、模组清单、顺序、规则、运行库和依赖决定缓存键。最多保留 8 份，每份不超过 1 MiB。损坏时重新扫描。未缓存运行时指针或执行过的补丁。相同配置第二次启动检查 `discovery cache=hit`。
- 比较相同阶段的托管堆、生成程序集字节数、元数据增量、Metal 最近采样值与进程占用。各项可能重叠，不能相加。低余量下在批次提交后尝试归还空闲分配页，沿用 3 秒冷却。连续三个 2 秒战斗窗口低于 26 FPS 才触发慢帧条件，降档仍需满足内存和空闲检查。

### M2.20.10～11 模型注册与初始化内存

[RitsuLib 0.6.27 的生命周期补丁](https://github.com/BAKAOLC/STS2-RitsuLib/blob/v0.6.27/src/Lifecycle/Patches/CoreLifecyclePatches.cs) 会在程序集变化时清空反射与模型缓存。参考 [Android ModelDbInitPatch](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/ModelDbInitPatch.cs) 保留补丁先于模型 ID 解析的顺序。

- 仅 DLL 模组启动临时调整已验证的原版类型数组，沿用游戏的构造与去重。第三方类型由原版发现流程追加。启动观察器检查实例类型和缓存顺序，成功或中止时撤销临时顺序。未提前调用 GetId，也未修改磁盘上的游戏或模组。
- 观察 MODEL REGISTERED 的 planned、rebuilt 或 cleared，然后确认 MODEL PLAN released、models-ready、verified 和可操作的主菜单。部分注册、缺失类型、重复类型或错误顺序仍需排查。新增模型需要独立验证其构造依赖。
- 模型阶段释放已处理的队列容量，保留场景任务和后续补丁需要的目标。启用房间内存管理时，DLL 启动余量低于 512 MiB 会停止可选图集预取、按需加载菜单并限频请求归还空闲页。菜单主动回收仍使用 256 MiB 门槛。对照相同设备的内存低点、加载时间及首战表现。
- 沿用 r47 的 v2 本地副本和 Harmony 桥接。先单开 RitsuLib 冷、热启动，再加内容模组进首战并读档。桌面回归无法验证 iOS Mono 的静态构造时机和 Metal 峰值。

### M2.20.13～18 Harmony 访问分析

对照 [RitsuLib 的目标解析器](https://github.com/BAKAOLC/STS2-RitsuLib/tree/v0.6.27/src/Patching) 和安卓 [RitsuLibCompatPatches](https://github.com/ModinMobileSTS/sts2-android-compat/blob/0e0fe31d9c6921148444fd933a1447fbc2172e85/STS2AndroidPortCompat/Patches/RitsuLibCompatPatches.cs)，在装载游戏程序集之前分析目标。保留原有功能和注册时序。

- 分析 GetTargets、TargetMethod(s)、属性访问器和单一具体类型的泛型目标，跟进基类及编译器生成的 MoveNext。候选重载仅用于分析。实际补丁仍由 Harmony 选择。
- 仅在已验证的游戏工作副本中将推断出的 Family 成员调整为 FamORAssem，沿相同虚槽传播至重写方法，遇到新槽停止。动态计算的名称、运行中生成的目标和转译器额外引用仍可能漏检。检查 wrappers unresolved 与实际访问异常。
- 缓存已解析的字段及方法标记和场景计划，读取时检查格式、摘要及行号范围。启动时重新应用并复核权限。旧缓存自动失效。快速启动关闭时保留离线扫描路径。
- 可在本地用可信的桌面探针程序集复核某版日志。该命令只加载探针，游戏和模组作为元数据读取。最后两个参数是构建号和去重后的预期引用数，日志不参与生成权限计划。

```sh
dotnet run --project JointProbe/Regression -c Release -- --access HOST.dll sts2.dll Airspire-Ritsu.bin Airspire-Code.txt 48.1 78
```

实机复核时先单开 RitsuLib，确认缓存首次生成和再次命中。检查角色选择、主菜单滚动和按钮点击，再测战斗与药水。比较相同阶段的可用内存、初始化耗时和警告次数。桌面扫描耗时不能代表 iOS 启动耗时。
