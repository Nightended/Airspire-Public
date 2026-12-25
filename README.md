# Airspire Public

Airspire 的 iPhone 和 iPad 运行时探针与本地文件检查工具。公开 CI 使用合成测试数据。

## 测试和构建

- [Airspire Public CI](https://github.com/Nightended/Airspire-Public/actions/workflows/public-ci.yml) 在推送到 main 和面向 main 的拉取请求中运行 Python 测试。
- main 上的推送或手动运行在测试通过后，还会用标准 macOS ARM64 runner 构建未签名的联合探针，默认产物为支持 iPhone、iPad 和本地 Mod 的 `-modlab-` 版。Actions 产物保留一天。[构建与补包说明](JointProbe/README.md)
- 探针验证 Godot、托管运行时和合成资源的载入。它不含 Spine 或 FMOD，无法执行原版游戏的 Boot 流程。IPA 无个人签名，构建验证与 iPad 实测各自记录。

本地使用 Python 3.11 或更高版本。

```sh
python -B -m unittest discover
python -B -m unittest discover -s InterpreterProbe
```

## 本地工具

[Godot 触控探针](probe/README.md)、[Godot C# 探针](CSharpProbe/README.md)和[外置合成程序集探针](InterpreterProbe/README.md)可在本地单独验证。Windows 的 airspire.py 只读生成授权游戏输入的清单。游戏文件、清单、存档、签名材料与设备日志均保存在本地。

## 第三方许可

仓库保留 [MonoApi MIT 许可](JointProbe/MonoApi/LICENSE)及[可选原生依赖通知](JointProbe/NativeNotices.txt)。探针产物另附 Godot 和 .NET 的许可证及第三方通知。
