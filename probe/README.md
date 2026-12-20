# Airspire 输入测试

独立的 Godot 4.5.1 项目，只使用引擎自带字体、几何图形和原创脚本。此目录不参与 SwiftUI 0.1.0 的打包，不需要游戏或 Steam。

在此目录用 Godot 控制台运行以下命令。应返回 0 并依次打印 Airspire icon check passed 和 Airspire input checks passed。无窗口测试检查底图尺寸、不透明度、命中、漏点、抬手和重置。

    godot --headless --path . --quit-after 120 -- --self-test

实际渲染和触控需要单独检查。在横屏下点亮四角与中心，橙色圆环应在手指落点处。中途切到后台再回来，确认计数保留、Resumes 增加且能继续。调整窗口大小会重置命中和漏点。再次完成后点击任意位置重测。记录分辨率、帧率、误触和恢复情况，不收集设备标识。

## iPad 构建

在有 Xcode 的 Mac 上从仓库根目录运行 `bash probe-build.sh`。

脚本只暂存工程配置、场景、脚本、导出预设和自制的 TouchProbe.svg。项目图标和 iOS 通用底图共用这一份 1024×1024 矢量图。脚本从 Godot 官方发行页下载 4.5.1 标准编辑器，通过无窗口自测后再下载导出模板，两者均核对同一发行版的 SHA-512。导出后检查图标目录中的 Contents.json、Icon-58.png 和 Icon-1024.png，再启动 Xcode 编译。模板中的全零团队字段只用于导出，不填写任何真实账号。Xcode 禁用签名。产物为 TouchProbe.ipa、校验文件和含提交号的 probe-report.json。

签名前在 Windows 对解压后的文件运行 `python -B probe_package.py TouchProbe.ipa`，比对报告的提交号、哈希、标识 app.airspire.touchprobe 和设备类型。测试程序独立安装。设备运行结果需单独记录。此测试通过也不能证明游戏可以启动。
