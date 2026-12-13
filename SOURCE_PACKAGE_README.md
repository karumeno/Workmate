# 从源码构建

桌面应用使用 .NET 8、Windows Forms 和 ASP.NET Core。请在 Windows x64 安装 .NET 8 SDK，确认 `dotnet --list-sdks` 列出 8.0。以下命令从仓库根目录执行，首次还原需要 NuGet 访问权限。

```powershell
dotnet build src/Workmate.App -c Release
dotnet test tests/Workmate.App.Tests -c Release
dotnet test tests/Workmate.WorkmateServer.Tests -c Release
dotnet build src/Workmate.ShareServer -c Release
dotnet build src/Workmate.WorkmateServer -c Release
```

## 组件准备

桌面项目按文件是否存在复制以下本机依赖。请在构建前将各组件及对应许可放入指定位置。

| 功能 | 来源 | 仓库内相对路径 |
| --- | --- | --- |
| PST/OST 解析 | [pstfree](https://github.com/sp00nznet/pstfree) 的 Windows 命令行程序，在上游项目运行 `cargo build --release --bin pstfree` | `installer/payload/Runtime/pstfree/pstfree.exe` 和 `vendor/pstfree/LICENSE` |
| PDF 拆页 | [pypdfium2 5.13.0](https://pypi.org/project/pypdfium2/5.13.0/) 的 Windows x64 包中 pypdfium2_raw | `vendor/pdfium/pdfium.dll` 和 `vendor/pdfium/licenses/` |
| 文本转换和识别 | 在工作台下载中心安装需要的组件 | 运行时数据目录下的 `Runtime` |

缺少对应依赖时，相关导入、拆页或识别功能受限。构建完整安装包前逐项核验。简体中文安装语言文件由 Kira 维护，来源见 [Inno Setup 简体中文翻译](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)。

## 验证

用独立的 `--data-root` 和端口启动。导入一封含文本附件的测试邮件，搜索正文和文件名，再从邮件浏览器定位附件。关闭应用后使用同一目录启动，核对邮件只显示一次。测试云同步时使用隔离的服务目录和测试邮箱。

`src` 包含客户端、插件和两个独立服务。`tests` 是自动化测试，`tools` 是数据库和检索辅助程序，`scripts` 用于打包和维护。涉及删除或迁移的维护脚本仅在核对过用途和备份的副本上运行。
