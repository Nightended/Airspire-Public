# Airspire 联合探针

公开工作流使用 Godot 4.5.1 .NET、Xcode 26.3 和 .NET SDK 9.0.313。探针仅使用构建时生成的合成 PCK、托管程序集与自制场景。

产物包含未签名的 `AirspireLab.ipa`、合成样本 `AirspireLab.zip`、校验和、验包报告及依赖许可。先验证 `SHA256SUMS`，再将匹配的样本 ZIP 用于对应版本的探针。使用自己的设备进行签名和安装。

公开构建只验证软件包。iPad 上可单独验证合成场景 A → B → A、托管脚本回读和输入。Spine、FMOD 和原版游戏文件不随公开探针分发。
