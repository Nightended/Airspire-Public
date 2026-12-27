# Airspire Public

Airspire 的 iPhone 和 iPad 运行时探针与本地文件检查工具。公开 CI 使用合成测试数据。

## 测试和构建

- [Airspire Public CI](https://github.com/Nightended/Airspire-Public/actions/workflows/public-ci.yml) 在推送到 main 和面向 main 的拉取请求中运行 Python 测试与 .NET 9 合成模组回归。
- main 上的推送或手动运行在测试通过后，还会用标准 macOS ARM64 runner 构建未签名的联合探针，默认产物为支持 iPhone、iPad 和本地 Mod 的 `-modlab-` 版。Actions 产物保留一天。[构建与补包说明](JointProbe/README.md)
- 探针验证 Godot、托管运行时和合成资源的载入。它不含 Spine 或 FMOD，无法执行原版游戏的 Boot 流程。IPA 无个人签名，构建验证与 iPad 实测各自记录。

本地使用 Python 3.11 或更高版本和 .NET 9 SDK。独立回归只使用临时合成数据，无需游戏文件、插件或 iOS 工作负载。

```sh
python -B -m unittest discover
python -B -m unittest discover -s InterpreterProbe
dotnet run --project JointProbe/Regression/Regression.csproj -c Release
```

## 本地模组兼容性

在「本地模组」里勾选一个第三方 DLL 版本，选择自动、同步补丁、目标工厂等待模型或等待主菜单，点击「保存或回退本地规则」。保存规则不会启用模组。核对选择并确认信任后，再点击「用于下次启动」。优先使用自动模式，只有确认目标工厂过早读取模型或场景时才调整时序。手动规则会关闭整组批量加速。

规则绑定已校验的安装包、游戏版本和 Harmony 桥接版本，仅使用启动器内置动作。更换安装包后需要重新设置。可选择「回退上一版规则」恢复上次设置。校验失效时按同步模式运行，可重新保存自动模式。应用内的完整性检查无法防御已经获得应用权限的恶意 DLL。

「上次模组兼容检查」显示本机诊断。预检通过后仍需检查主菜单和实际玩法。导出诊断 ZIP 时，若有兼容记录，附加的 `mods.tsv` 只包含匿名序号、阶段、问题分类和规则。

## 本地工具

[Godot 触控探针](probe/README.md)、[Godot C# 探针](CSharpProbe/README.md)和[外置合成程序集探针](InterpreterProbe/README.md)可在本地单独验证。Windows 的 airspire.py 只读生成授权游戏输入的清单。游戏文件、清单、存档、签名材料与设备日志均保存在本地。

## 第三方许可

仓库保留 [MonoApi MIT 许可](JointProbe/MonoApi/LICENSE)及[可选原生依赖通知](JointProbe/NativeNotices.txt)。探针产物另附 Godot 和 .NET 的许可证及第三方通知。
