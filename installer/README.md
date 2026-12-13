# Windows 安装包

先完成[构建与组件准备](../SOURCE_PACKAGE_README.md)。使用干净的构建目录。发布目录中的文件会被安装器递归收集，个人运行目录应与发布目录分开。

## Inno Setup

在 Windows x64 上使用 PowerShell 7、.NET 8 SDK 和 Inno Setup 6.5 或更高版本。将编译器加入 PATH 后，在仓库根目录执行。

```powershell
./scripts/Publish-Desktop.ps1
ISCC.exe installer/Workmate.iss
```

发布脚本校验 apphost 和 Python 归档的 SHA-256。桌面发布目录是 `outputs/Workmate-Desktop-win-x64-DotNet8`，安装器输出到 `outputs/Workmate-Installer`。

## WiX

`installer/prepare_payload.py` 为离线 MSI 准备组件和 `Payload.wxs`。先在隔离的构建机准备脚本所需的 Python、OCR 模型及工具，检查 `python installer/prepare_payload.py --help` 所列选项。生成清单后执行 `dotnet build installer/Workmate.Installer.wixproj -c Release`。

在干净的 Windows 用户环境中安装，确认启动进入设置页面、邮件库为空、可选组件状态与实际文件一致。
