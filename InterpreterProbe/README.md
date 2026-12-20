# M2.4b · 外置依赖与宿主回调

此探针使用独立 .NET iOS 宿主，验证两个外置合成程序集的协作。

## 真机验收

1. 在配置好 iOS 工作负载的 Mac 上使用 `build-unsigned-ios.sh` 构建。验包通过后，只解压一次构建产物。保留里面的 `AirspirePair.zip` 原名和内容。
2. 安装同一份产物中的 `M24PinnedInterpreter-unsigned.ipa`，将内层 ZIP 存到“我的 iPad”本地目录。核对屏幕上的 Build 编号、尝试次数和提交前 8 位。
3. 点 **Choose AirspirePair.zip (offline)**，选择内层 ZIP。记录 PICKER 的完整输出。成功应包含 `PINNED PAIR: 113 | DEP: 55 | CALLBACK: 1`。
4. 断网后从多任务界面彻底退出，再打开并重新选择同一文件。记录能否复现。失败时保留屏幕上的版本、阶段和异常信息。

## 如何判定成功

宿主先核对文件名、64 KiB 上限和构建时固定的整包 SHA-256，再从内存中读取两个 DLL。每次选择都会复核，即便程序集已经加载。哈希相同的样本可复用，哈希本身无法区分内容相同的不同构建。

入口程序集调用依赖中的 `ProbeMath.Check(8)`，再把结果和类型传回宿主。宿主检查依赖实例、类型、返回值 `55` 和恰好一次回调，最终得到 `55 × 2 + 3 = 113`。验包脚本检查 IPA 中的宿主摘要、链接后的 netstandard，以及是否混入与样本同名或内容完全相同的文件。验包通过和真机执行分别记录。

## Windows 本地回归

在本目录使用 PowerShell 7、.NET 7 SDK 和 Python 3 运行以下命令。Windows 测试使用独立桌面宿主，覆盖缺失、错误摘要、超限和成功后再次选择的情况。

```powershell
pwsh -NoProfile -File ./Prepare-Fixtures.ps1 -TestWindows
python -B -m unittest test_verify_m24_ipa test_generate_build_identity
```
