# 从 Coremail 导入

正常退出 Coremail，复制一个完整账号目录。在 Workmate 选择「从 Coremail 导入」，指向副本中直接包含以下三项的目录。

- `mail.edbx2` 提供正文索引。
- `setting.edbx2` 提供文件夹信息。
- `mails` 保存本地正文容器。

导入器根据索引定位正文，然后沿文件夹父子关系重建路径。同一封邮件可以对应多个来源。缺少本地正文的记录计入缺失数，无法还原目录层级时归入未分类。

## 核对导入结果

先检查一封带附件的邮件和一封位于子文件夹中的邮件。出现缺失时确认客户端已经下载完整正文。遇到索引校验失败时关闭客户端并重新复制完整目录。重复导入同一路径会按来源匹配，移动副本可能产生额外来源关联。

单个输入文件上限为 512 MB，解码正文上限为 256 MB。解析逻辑和合成样本分别见 [CoremailImport.cs](../src/Workmate.App/CoremailImport.cs) 和 [CoremailTests.cs](../tests/Workmate.App.Tests/CoremailTests.cs)。
