# 邮件分类接口

本地基础路径为 `/api/mail-home`。调用方使用工作台提供的本机鉴权方式。为每个独立整理任务设置固定的 `consumer`，以隔离进度和补充规则。

| 顺序 | 请求 | 处理方式 |
| --- | --- | --- |
| 1 | `GET /policy?consumer=workbuddy` | 读取策略，固定本轮 policyVersion |
| 2 | `GET /context?consumer=workbuddy` | 获取初始化状态、游标和用户关注事项 |
| 3 | `GET /changes?consumer=workbuddy&limit=100` | 取出一页变动，保留邮件 ID 和 revision |
| 4 | `POST /updates` | 使用应用返回的游标范围提交同一批次，核对 committedCursor |

## 提交约定

请求体使用 JSON，最大 4 MiB。`mode` 为 `bootstrap` 或 `changes`。每批提供 `consumer`、`batchId`、`policyVersion`、`fromCursor` 和 `toCursor`。仅在初始化末批将 `completeBootstrap` 设为 true。

每个 `emails` 条目保留 `emailId`、`revision`、`level`、`baseScore`、`groupTitle` 和 `reason`。`topics` 使用稳定话题键。按证据填写 `topicSummaries`、`interests`、`tracking`、`progress`、`events` 与 `tasks`。字段定义见 [FocusUpdate](../src/Workmate.App/MailStore.Personalization.cs)。

连接中断时保留原批次编号与内容以便核对。收到 409 时重新读取策略与上下文，核对游标后重新取数。不要跳过尚未成功提交的页。
