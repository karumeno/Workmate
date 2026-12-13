# Workmate

Workmate 是面向 Windows 的本地邮件工作台。它把邮件、附件、话题和待办放在一起，帮助你在处理一件事时找回原文、看清进度，并把需要整理的材料交给授权的 AI 助手。

例如，供应商发来一份新报价，随后又在回复里改了交付日期。你可以在同一话题里核对两封邮件，检索附件中的价格条款，再让 WorkBuddy 生成一份差异清单。打开清单里的原始材料，核实日期和金额后，再决定如何回复。

## 从收件到审核

| 工作环节 | Workmate 能做什么 | 需要你判断的内容 |
| --- | --- | --- |
| 收集 | 通过 IMAP 同步或从本地邮箱档案导入，保存邮件来源和附件 | 哪些账号、目录可以纳入知识库 |
| 检索 | 提取文档文字，对扫描件执行 OCR，按正文、附件和会话查找 | 引用的版本、数字和上下文是否正确 |
| 整理 | 向授权的 Agent 提供增量邮件和已有话题，接收分类、日程和待办 | 哪些事项值得持续跟进 |
| 交付 | 派发一次性任务，在 AI 工作清单中展示运行记录和文件 | 审阅草稿、批准材料、手动发送 |

这里把人发现任务、AI 按要求执行称为 **L2 辅助工作**。配置定期整理后，Agent 可以从新邮件中发现事项，提前准备材料，交给人审核。这是 Workmate 关注的 **L3 条件自动化**。邮件接收、Agent 整理和人工审核各有自己的运行条件。

## 在本机启动

使用 Windows x64 和 .NET 8 SDK，在仓库根目录运行以下 PowerShell 命令。

```powershell
dotnet run --project src/Workmate.App -- --data-root "$env:LOCALAPPDATA\WorkmateDemo" --port 9393
```

打开 [本地主页](http://127.0.0.1:9393/)，先导入一封自建的测试邮件，确认可以打开原文，再配置邮箱。常规启动端口为 `9292`。应用首次启动时自行创建 SQLite 数据库。PST/OST 导入、PDF 拆页和 OCR 的依赖见[构建说明](SOURCE_PACKAGE_README.md)。

## 使用指南

- [首次设置与任务中心](docs/首次设置与任务中心.md) · [Coremail 导入](docs/Coremail导入说明.md) · [显示适配](docs/高DPI与小屏幕适配.md)
- [附件与 OCR](docs/COMPANY_AI_PROCESSING.md) · [批量处理](docs/COMPANY_AI_BULK_UPLOAD.md) · [后台资源策略](docs/锁屏与后台资源策略.md)
- [主页与工作清单](docs/MAIL_HOME_AGENT.md) · [MCP 工具](docs/MCP_SKILL_INTERFACE.md) · [分类接口](docs/AI_AGENT_MAIL_CLASSIFICATION_API.md)
- [整理策略](docs/MAIL_AGENT_POLICY_DATABASE.md) · [个性化规则](docs/MAIL_PERSONALIZATION_DEVELOPMENT_PROMPT.md) · [插件架构](docs/PLUGIN_ARCHITECTURE.md)
- [云同步服务](docs/WORKMATE_SYNC_SERVER.md) · [分享服务](docs/SHARE_SERVER_IIS.md) · [安装包制作](installer/README.md)

## 数据边界

邮件库和附件保存在所选数据目录。启用云同步会传输加密的同步包。授权外部 Agent 后，其运行环境可以处理工具返回的内容。使用前应确认资料的访问与外发范围。把数据目录、生成的 Agent 配置和服务端存储放在源码目录之外。

Workmate 自有代码采用 [MIT 许可证](LICENSE)。第三方依赖各自适用其授权条款。
