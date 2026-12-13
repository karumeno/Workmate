# 跨设备云同步

在每台设备上选择同一地区并验证邮箱。按界面提示完成设备审批。中国区入口为 https://my1ai.cn/workmate/ ，美国区入口为 https://myai-worker.com/workmate/ 。两个区域独立保存授权和同步包。

客户端先查询设备列表，再下载有变动的包，在本机校验签名、解密并合并，按需上传本机快照。云端同步包用于主页和相关决定。完整邮件备份还需要保留本地数据库与附件。

## 自托管

```powershell
dotnet publish src/Workmate.WorkmateServer -c Release -o outputs/sync
```

为服务进程设置 `WORKMATE_CLOUD_REGION`（cn 或 us）和 `WORKMATE_STORE`（独立、可写、持久化目录）。通过部署环境为验证邮件配置 SMTP 主机、端口、发件地址和受保护的认证信息，配置项见 [MailboxVerification.cs](../src/Workmate.WorkmateServer/MailboxVerification.cs)。使用 HTTPS 入口，将外部 `/workmate/` 前缀映射到服务根路径。客户端和服务端按区域设置 `WORKMATE_CLOUD_CN_URL` 或 `WORKMATE_CLOUD_US_URL`。代理应传递授权头并允许 GET、POST 和 PUT。

## 故障定位

| 观察结果 | 核对项目 |
| --- | --- |
| `GET /health` 返回 200 | 确认 region 和 protocolId 为目标区域及协议 3 |
| 已认证的 `GET /v3/sync/` 返回 401 | 核对设备授权、目标区域和代理传递的授权头 |
| 上传返回 409 | 核对设备版本和云端已存版本 |
| 返回 500 | 按请求时间查看应用异常和 SQLite 存储权限 |
| 主页缺少当天数据 | 对比 Agent 提交游标、checkedAt 和 appliedAt，核对选中日期 |

匿名探测同步接口时 401 属于预期。本地 `ready` 描述已保存的验证状态。整轮同步完成后 `checkedAt` 更新，应用快照时间取决于是否有可合并的内容。
