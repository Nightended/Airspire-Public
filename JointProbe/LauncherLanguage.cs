using System;
using System.Collections.Generic;
using Godot;

internal sealed class LauncherLanguage
{
    private const string Path = "user://Airspire-language.cfg";
    internal bool IsChinese { get; private set; } = true;

    internal void Load()
    {
        if (!FileAccess.FileExists(Path)) return;
        using var config = new ConfigFile();
        if (config.Load(Path) == Error.Ok)
            IsChinese = config.GetValue("launcher", "language", "zh_CN").AsString() != "en";
    }

    internal Error Select(bool chinese)
    {
        using var config = new ConfigFile();
        config.SetValue("launcher", "language", chinese ? "zh_CN" : "en");
        var result = config.Save(Path);
        if (result == Error.Ok) IsChinese = chinese;
        return result;
    }

    internal string Get(string english) =>
        IsChinese && Chinese.TryGetValue(english, out string translated) ? translated : english;

    // Keep diagnostic text and paths intact after translating their visible status prefixes.
    internal string Detail(string text)
    {
        if (!IsChinese || text.Length == 0) return text;
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (var (prefix, translated) in Prefixes)
            {
                if (!lines[i].StartsWith(prefix, StringComparison.Ordinal)) continue;
                lines[i] = translated + (prefix is "REJECTED   " or "PACK ERROR   "
                    ? Detail(lines[i][prefix.Length..]) : lines[i][prefix.Length..]);
                break;
            }
            lines[i] = Get(lines[i]);
        }
        return string.Join("\n", lines);
    }

    private static readonly (string Prefix, string Chinese)[] Prefixes = {
        ("REJECTED   ", "校验失败："), ("PACK ERROR   ", "资源包错误："),
        ("MISSING ", "缺少 "), ("Missing ", "缺少 "), ("Cannot read ", "无法读取 "),
        ("Cannot copy ", "无法复制 "),
        ("SIZE ", "文件大小不符："), ("Expected ", "预期大小 "),
        ("SHA256 MISMATCH ", "SHA-256 不匹配："), ("CHANGED ", "文件已更改："),
        ("WRONG TYPE ", "文件类型错误："), ("LINK OR DEVICE ", "文件类型不受支持："),
        ("Previous folder   ", "原游戏备份："),
        ("Preparing game textures ", "正在准备游戏纹理 "),
        ("Preparing Mod texture ", "正在准备 Mod 纹理 "),
        ("Unknown Mod texture path: ", "找不到 Mod 对应的原版纹理："),
        ("Unsupported Mod texture target: ", "当前不支持此 Mod 纹理："),
        ("Mod PNG must match the original texture size: ", "Mod PNG 必须与原版纹理尺寸一致："),
        ("Could not decode Mod PNG: ", "无法解码 Mod PNG："),
        ("Encoding texture ", "正在转换纹理 "),
        ("Preparing effects ", "正在准备特效 "),
        ("Drawing effects ", "正在绘制特效 ")
    };

    private static readonly Dictionary<string, string> Chinese = new(StringComparer.Ordinal) {
        ["Start"] = "启动游戏",
        ["Pause before menu"] = "菜单绘制前暂停",
        ["Menu particles off"] = "关闭菜单粒子",
        ["Animated backdrop off"] = "关闭动态背景",
        ["Warm all effects"] = "预热全部特效",
        ["Staged preload"] = "分阶段预加载",
        ["1 request"] = "并发 1",
        ["2 requests"] = "并发 2",
        ["Perf HUD"] = "性能监测",
        ["Show available process memory and frames per second during play."] = "游玩时显示进程可用内存和帧率。",
        ["Game files & saves"] = "游戏文件与存档",
        ["Local Mods"] = "本地 Mod",
        ["Texture Mods use the separate Mod Lab saves."] = "纹理 Mod 使用 Mod Lab 的独立存档。",
        ["Next launch Mod"] = "下次启动的 Mod",
        ["Off"] = "关闭",
        ["Use for next launch"] = "用于下次启动",
        ["Import Mod ZIP"] = "导入 Mod ZIP",
        ["Check DLL Mod ZIP"] = "检查 DLL Mod ZIP",
        ["Prove Harmony interpreter"] = "验证 Harmony 解释器",
        ["Place Airspire-Harmony.bin in the Mod Lab folder."] = "请将 Airspire-Harmony.bin 放入 Mod Lab 的应用目录。",
        ["Restart Mod Lab before starting the game."] = "启动游戏前请彻底退出再打开 Mod Lab。",
        ["HARMONY BLOCKED / Mono metadata updates unavailable"] = "Harmony 未启动：Mono 元数据更新不可用。",
        ["HARMONY BLOCKED / Expected the iOS interpreter"] = "Harmony 未启动：运行模式不符合 iOS 解释器预期。",
        ["HARMONY PROOF PASSED / 6 -> 18 -> 24"] = "Harmony 通过：合成方法结果 6 → 18 → 24。",
        ["DLL Mod inspection complete. Execution is disabled."] = "DLL Mod 检查完成，当前版本仍关闭 DLL 执行。",
        ["DLL Mod inspection failed"] = "DLL Mod 检查失败",
        ["Game assembly verification failed."] = "游戏程序集校验失败。",
        ["Invalid DLL Mod ZIP layout."] = "DLL Mod ZIP 的文件结构无效。",
        ["Invalid DLL Mod manifest."] = "DLL Mod 清单无效。",
        ["Duplicate DLL Mod manifest."] = "DLL Mod 清单重复。",
        ["Choose a ZIP with BaseLib.json or QuickRestart.json."] = "请选择包含 BaseLib.json 或 QuickRestart.json 的 ZIP。",
        ["DLL Mod must be managed IL."] = "DLL Mod 须使用托管 IL。",
        ["DLL identity does not match the Mod manifest."] = "DLL 名称与 Mod 清单不一致。",
        ["Invalid DLL Mod package size."] = "DLL Mod 文件大小无效。",
        ["Invalid DLL Mod version."] = "DLL Mod 版本号无效。",
        ["Choose a Mod ZIP."] = "请选择 Mod ZIP。",
        ["Copying Mod ZIP..."] = "正在复制 Mod ZIP…",
        ["Checking Mod package..."] = "正在检查 Mod 包…",
        ["Mod import failed"] = "Mod 导入失败",
        ["Mod imported. Select it for the next launch."] = "Mod 已导入，可以选中后用于下次启动。",
        ["Could not read selected Mod ZIP."] = "无法读取所选 Mod ZIP。",
        ["Could not copy selected Mod ZIP."] = "无法复制所选 Mod ZIP。",
        ["Invalid local Mod folder."] = "本地 Mod 目录无效。",
        ["Invalid local Mod package name."] = "本地 Mod 包名称无效。",
        ["Invalid local Mod package."] = "本地 Mod 包无效。",
        ["Invalid mod.json."] = "mod.json 无效。",
        ["Local Mod ZIP exceeds 64 MiB."] = "本地 Mod ZIP 超过 64 MiB。",
        ["An installed Mod ZIP has changed."] = "已安装的 Mod ZIP 已发生变化。",
        ["Only bounded PNG textures are supported."] = "此版本仅支持大小在限制内的 PNG 纹理。",
        ["Local Mod texture budget exceeded."] = "Mod 纹理解码后的总大小超过限制。",
        ["Mod needs mod.json and at least one PNG."] = "Mod 包须包含 mod.json 和至少一张 PNG。",
        ["Mod game version does not match Windows v0.115.0."] = "Mod 适用版本与 Windows v0.115.0 不匹配。",
        ["This Mod has dependencies. This version supports one standalone texture Mod."] = "此 Mod 需要依赖。当前每次可启用一个独立纹理 Mod。",
        ["Invalid or oversized Mod PNG."] = "Mod PNG 无效或尺寸过大。",
        ["Invalid Mod PNG length."] = "Mod PNG 文件长度无效。",
        ["Invalid Mod PNG pixels."] = "Mod PNG 像素数据无效。",
        ["Mod texture was already loaded. Restart Airspire Mod Lab."] = "目标纹理已加载，请重启 Airspire Mod Lab。",
        ["Could not prepare Mod texture pack."] = "无法准备 Mod 纹理包。",
        ["Could not mount Mod textures."] = "无法挂载 Mod 纹理。",
        ["Reopen Mod Lab to start without a Mod."] = "重新打开 Mod Lab 后，可直接按原版启动。",
        ["Presets"] = "启动预设",
        ["Check files"] = "校验文件",
        ["Mount PCK"] = "挂载资源包",
        ["Mount used"] = "已挂载",
        ["Resources"] = "资源测试",
        ["Types"] = "类型",
        ["Map"] = "映射",
        ["Unified"] = "联合探针",
        ["Language"] = "语言",
        ["Could not save language preference."] = "无法保存语言设置。",
        ["Close"] = "关闭",
        ["Cancel"] = "取消",
        ["Current game"] = "当前游戏版本",
        ["Last full check"] = "最近完整校验",
        ["Required files present"] = "所需文件齐全",
        ["Pending"] = "尚未校验",
        ["Failed"] = "失败",
        ["SHA-256 passed (3/3)"] = "SHA-256 校验通过（3/3）",
        ["App folder unavailable"] = "无法访问应用目录",
        ["No active game folder"] = "未导入游戏",
        ["Unknown game version"] = "未知游戏版本",
        ["Config"] = "预设",
        [" (edited)"] = "（有未保存的调整）",
        ["Current save"] = "当前存档",
        ["Backup"] = "备份",
        ["Size unavailable"] = "大小未知",
        ["Check game"] = "校验游戏",
        ["Verify & import game"] = "校验并导入游戏",
        ["Import game"] = "导入游戏",
        ["Choose the folder containing release_info.json and SlayTheSpire2.pck in Files."] = "在「文件」中选择包含 release_info.json 和 SlayTheSpire2.pck 的游戏目录。",
        ["Select a game folder in Files."] = "请在「文件」中选择游戏目录。",
        ["Selected game folder"] = "选中的游戏目录",
        ["Copying game files..."] = "正在复制游戏文件…",
        ["Select a save ZIP in Files."] = "请在「文件」中选择存档 ZIP。",
        ["Choose where to save the ZIP in Files."] = "请在「文件」中选择 ZIP 的保存位置。",
        ["Copying save ZIP..."] = "正在复制存档 ZIP…",
        ["Choose a save ZIP"] = "请选择存档 ZIP。",
        ["Could not read selected save ZIP"] = "无法读取所选存档 ZIP。",
        ["Could not copy selected save ZIP"] = "无法复制所选存档 ZIP。",
        ["Save ZIP exported."] = "存档 ZIP 已导出。",
        ["Export diagnostic ZIP"] = "导出脱敏日志 ZIP",
        ["Diagnostic ZIP exported."] = "脱敏日志 ZIP 已导出。",
        ["Diagnostic export failed"] = "日志导出失败",
        ["Preparing diagnostic ZIP..."] = "正在准备脱敏日志 ZIP…",
        ["No diagnostic samples to export."] = "暂无可导出的诊断记录。",
        ["Files operation failed"] = "「文件」操作失败。",
        ["Could not open Files"] = "无法打开「文件」。",
        ["Could not read selected game folder"] = "无法读取选中的游戏目录。",
        ["Choose the game folder"] = "请选择游戏目录。",
        ["Cannot create temporary import folder"] = "无法创建临时导入目录。",
        ["Launch configs"] = "启动预设",
        ["Place new game files in Game Import."] = "请将要导入的游戏文件放入 Game Import 目录。",
        ["Game backups"] = "选择游戏备份",
        ["No game backups"] = "暂无游戏备份",
        ["Roll back game"] = "回退游戏版本",
        ["Roll back game files?"] = "回退游戏文件？",
        ["Check the selected backup and keep the current game files as a new backup."] = "校验所选备份，并将当前游戏文件保留为新备份。",
        ["Verify & roll back"] = "校验并回退",
        ["Backup version"] = "备份版本",
        ["Back up save"] = "备份存档",
        ["Restore backup"] = "恢复备份",
        ["Export ZIP"] = "导出 ZIP",
        ["Import ZIP"] = "导入 ZIP",
        ["Copy a save ZIP to the Airspire folder in Files, then select it here."] = "在「文件」App 中将存档 ZIP 复制到 Airspire 目录，再在此选择。",
        ["Launch presets"] = "启动预设",
        ["Quality · Balanced"] = "画质 · 均衡",
        ["Quality · Native clarity"] = "画质 · 原生清晰",
        ["iPad · Fit 4:3"] = "iPad · 适配 4:3",
        ["iPad · Fit 16:9"] = "iPad · 适配 16:9",
        ["Adaptive layout"] = "自适应布局",
        ["Touch assist"] = "触控辅助",
        ["Card reader · {0}%"] = "读牌字号 · {0}%",
        ["Read hand"] = "查看手牌",
        ["Back to hand"] = "返回手牌",
        ["Cancel card"] = "取消出牌",
        ["Confirm card"] = "确认选牌",
        ["Buy relic"] = "确认购买",
        ["No hand cards to read."] = "当前没有可查看的手牌。",
        ["Default"] = "默认",
        ["Diagnostics"] = "性能诊断",
        ["New configuration name"] = "新预设名称",
        ["Use selected"] = "应用所选",
        ["Update active from home"] = "用首页设置更新预设",
        ["Save home switches as new"] = "将首页设置另存为新预设",
        ["Configuration applied to home switches."] = "已将预设应用到首页。",
        ["Active configuration updated."] = "已更新当前预设。",
        ["Configuration saved and selected."] = "已保存并启用预设。",
        ["Could not read saved launch configurations"] = "无法读取已保存的启动预设。",
        ["Enter a name of 1–28 characters."] = "请输入 1 至 28 个字符的名称。",
        ["A configuration already uses that name."] = "已有同名预设。",
        ["Save a copy to customize this configuration."] = "请另存为新预设后再自定义。",
        ["Using Default."] = "已使用默认预设。",
        ["Concurrency"] = "并发",
        ["on"] = "开",
        ["off"] = "关",
        ["Import save ZIP from Files"] = "从「文件」导入存档 ZIP",
        ["Import as backup"] = "导入为备份",
        ["Copy a save ZIP to the Airspire folder in Files"] = "请先将存档 ZIP 复制到「文件」中的 Airspire 目录",
        ["Imported as a save backup. Select it to restore."] = "已导入为存档备份，可选择恢复。",
        ["Save backup created."] = "已创建存档备份。",
        ["Exported to Files"] = "已导出到「文件」",
        ["Working with local saves..."] = "正在处理本地存档…",
        ["Save operation failed"] = "存档操作失败",
        ["Save backup restored."] = "已恢复存档备份。",
        ["Restore cancelled."] = "已取消恢复。",
        ["Keep the current save as a backup and restore a copy of the selected save."] = "将当前存档归档，然后恢复所选备份的副本。",
        ["Restore & Boot"] = "恢复并启动",
        ["Restore {0}?"] = "恢复 {0}？",
        ["No current save to export"] = "没有可导出的当前存档。",
        ["No current save to back up"] = "没有可备份的当前存档。",
        ["Invalid save backup"] = "无效的存档备份。",
        ["Choose a ZIP from the app folder"] = "请选择应用目录中的 ZIP 文件。",
        ["Save ZIP is too large"] = "存档 ZIP 过大。",
        ["Too many save ZIP entries"] = "存档 ZIP 包含过多项目。",
        ["Invalid save ZIP entry type"] = "存档 ZIP 包含无效的文件类型。",
        ["Invalid save file type"] = "存档文件类型无效。",
        ["Save ZIP exceeds 256 MiB"] = "存档解包后超过 256 MiB。",
        ["Save folder is empty"] = "存档目录为空。",
        ["Truncated save file"] = "存档文件不完整。",
        ["Save file length changed"] = "存档文件大小发生变化。",
        ["Save ZIP must contain a default folder"] = "存档 ZIP 须包含 default 目录。",
        ["Invalid or repeated save ZIP path"] = "存档 ZIP 中有无效或重复路径。",
        ["Save folder nesting is too deep"] = "存档目录嵌套过深。",
        ["Invalid save ZIP path"] = "存档 ZIP 路径无效。",
        ["Conflicting save ZIP paths"] = "存档 ZIP 路径冲突。",
        ["Boot needs native plugins and a clean launch. Restart app."] = "启动需要原生插件。请确认插件已补齐后重开应用。",
        ["Loading NGame"] = "正在启动游戏",
        ["Switching to landscape..."] = "正在切换到横屏…",
        ["Checking folder..."] = "正在检查文件…",
        ["Read-only check"] = "只读校验",
        ["Import"] = "导入",
        ["Game rollback"] = "游戏回退",
        ["App folder"] = "应用目录",
        ["CANCELLED"] = "已取消",
        ["Game imported."] = "游戏已导入。",
        ["Game backup restored."] = "已恢复游戏备份。",
        ["MATCH 3/3   Starting..."] = "三个文件均通过校验，正在启动…",
        ["MATCH   3/3   SHA-256 OK"] = "三个文件均通过 SHA-256 校验。",
        ["Game files verified."] = "游戏文件校验通过。",
        ["Checking texture overlay cache"] = "正在检查纹理覆盖缓存",
        ["Finishing game textures"] = "正在完成游戏纹理处理",
        ["Verifying texture overlay"] = "正在校验纹理覆盖包",
        ["Checking scene overlay cache"] = "正在检查场景覆盖缓存",
        ["Preparing scene overlay"] = "正在准备场景覆盖包",
        ["Verifying scene overlay"] = "正在校验场景覆盖包",
        ["Releasing effects"] = "正在释放预热特效",
        ["BOOT STOP"] = "启动中止",
        ["Avail"] = "可用内存",
        ["MENU READY"] = "主菜单已就绪",
        ["SAVE ERROR"] = "存档失败",
        ["First boot"] = "正在启动",
        ["Missing runtime API / Airspire-Boot.txt"] = "缺少运行时接口，请查看 Airspire-Boot.txt",
        ["Startup failed / Airspire-Boot.txt"] = "启动失败，请查看 Airspire-Boot.txt",
        ["SAVE ERROR / EXIT CANCELLED"] = "存档失败，已取消退出"
    };
}
