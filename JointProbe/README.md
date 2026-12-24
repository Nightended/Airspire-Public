# Airspire 联合探针

公开工作流使用 Godot 4.5.1 .NET、Xcode 26.3 和 .NET SDK 9.0.313。探针仅使用构建时生成的合成 PCK、托管程序集与自制场景。

产物包含未签名的 `AirspireLab.ipa`、合成样本 `AirspireLab.zip`、校验和、验包报告及依赖许可。先验证 `SHA256SUMS`，再将匹配的样本 ZIP 用于对应版本的探针。使用自己的设备进行签名和安装。

公开构建只验证软件包。真机上可单独验证合成场景 A → B → A、托管脚本回读和输入。Spine、FMOD 和原版游戏文件不随公开探针分发。

## iPhone 和 iPad 测试版

推送到 `main` 后会自动构建 `universal`。在 GitHub Actions 的 **Airspire Public CI → Run workflow** 手动构建时也默认选择 `universal`。下载名称含 `-universal-` 的产物。测试版 `Airspire Test` 面向 iOS / iPadOS 16.0 及以上的 arm64 设备。需要 iPad 专版 `Airspire Lab` 时，手动将 `device_family` 改为 `ipad`。

测试版使用独立标识 `app.airspire.jointprobe.universal`。签名时保留与稳定版不同的标识，两版可在同一台 iPad 并存，各自使用独立的存档和缓存。将测试版配套的样本 ZIP 和本地测试输入放入文件 App 中的 `Airspire Test` 目录。

真机启动日志中的 `DISPLAY` 记录进入游戏前及主菜单的机型、系统版本、窗口、视口和安全区。它用于定位横屏时的画面遮挡与触点偏移。Actions 日志中的 `BUILD START` 和 `BUILD END` 标记主要编译阶段及耗时。

## 本地补包与复现

在仓库根目录执行下列命令。公开压缩包的 SHA-256 使用 Actions 发布的值，插件供体的 SHA-256 使用本地留存的已验证值。输出目录的上一级须已存在。补包会核验 Godot 绑定、三个插件和匹配的样本，生成未签名 IPA、样本 ZIP 和校验记录。

```sh
python -B -m JointProbe.repack_ios PUBLIC_ARTIFACT.zip LOCAL_DONOR.ipa NEW_OUTPUT_DIR --artifact-sha256 PUBLIC_SHA256 --donor-sha256 DONOR_SHA256
```

用同一份公开包和本地供体重做时，可加 `--expected-ipa-sha256 BASELINE_SHA256` 核对产物。Actions 将构建编号和尝试次数写入应用和样本。从同一提交重新构建后，使用新一轮的公开包与配套样本验收。

## 启动器语言

启动器首次打开使用简体中文。可在首页的语言下拉框切换到 **English**，选择会保存在本机。游戏本体的语言继续在游戏设置中选择。

## 本地游戏版本与存档

首页显示当前游戏版本、缺少的文件和最近一次完整校验的结果。**Start** 会在启动前再校验游戏文件。当前支持 Windows v0.115.0。

把 `release_info.json`、`SlayTheSpire2.pck` 和 `data_sts2_windows_x86_64/sts2.dll` 按原目录结构放到应用目录下的 `Game Import`，在启动器选择 **Game files & saves → Verify & import game**。三个文件都须通过大小和 SHA-256 校验。通过后 `Game Import` 成为 `Game`，原有 `Game` 移到备份目录。游戏依赖 `AirspireDeps.zip` 放在应用目录下。

游戏文件和存档的备份列表显示日期和大小。选择游戏备份后，点 **Roll back game** 并确认，所选备份通过完整校验后才会启用，当前游戏目录会归档为新的备份。

选择游戏备份时，页面会根据该目录的版本文件识别版本。回退时仍会完整校验游戏文件。当前兼容 Windows v0.115.0。

选择当前档或任一备份后，点 **Export ZIP** 将文件写入「文件」App 中的 Airspire 目录。导入时，将带 `default/` 根目录的 ZIP 复制到同一目录，点 **Import ZIP** 并选择文件。导入的 ZIP 会加入存档备份列表。单个 ZIP 最多包含 4096 项，解包后的文件总大小上限为 256 MiB。选择 **Restore backup** 并确认后，当前档会先归档。

## 启动配置

在首页点 **Presets**，选中配置可预览分阶段预加载、并发、特效预热和 Perf HUD，点 **Use selected** 启用。**Default** 使用现有默认选项。**Diagnostics** 开启 Perf HUD 并关闭全量特效预热。选中的配置会写入本机，重开启动器后自动恢复。

先调整首页开关，再输入配置名，点 **Save home switches as new** 创建并启用一套配置。自定义配置可以用 **Update active from home** 保存后续调整。配置保存预载开关和 1／2 路并发、特效预热、菜单粒子和背景、菜单绘制暂停及 Perf HUD。首页临时改动会立即用于本次启动，保存后可在下次复用。同一份游戏文件和存档可以配合多套配置使用。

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
