# 在 IIS 部署分享服务

分享服务独立运行。仅在需要对外提供限时分享时部署。使用 Windows Server、IIS 和 .NET 8 Hosting Bundle。

1. 在仓库根目录执行 `dotnet publish src/Workmate.ShareServer -c Release -o outputs/share`。将发布内容部署到独立站点，使用独立应用池和 HTTPS 域名。
2. 通过部署配置设置 `Share__PublicBaseUrl` 为 HTTPS 站点根地址。选择 `Share__SqlitePath` 或 `ConnectionStrings__ShareMySql` 中的一种。SQLite 文件放在站点目录之外，并为应用池授予该数据目录的读写权限。
3. 在服务器私有配置中注入 `Share__UploadToken`，使用至少 32 个随机可打印 ASCII 字符。认证值只在部署环境配置。
4. 请求 `GET /health`。使用合成材料验证 `POST /api/shares`，再从返回的链接检查正文和允许分享的附件。到期后验证链接不可访问。

`/s/{key}` 路径用于读取分享内容。限制访问日志的可见范围，排查时只记录路由类型、时间、状态码和错误类型。
