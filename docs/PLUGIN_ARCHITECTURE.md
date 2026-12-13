# 模块与插件

| 项目 | 职责 |
| --- | --- |
| Workmate.App | 桌面窗口、本机 HTTP、邮件库、任务状态和文件访问 |
| Workmate.Plugin.Abstractions | 模块接口、能力描述与请求响应类型 |
| Workmate.Plugin.WorkBuddy | 发现账号、写入调度任务、查询会话和枚举工作目录 |
| Workmate.WorkmateServer | 设备授权及加密同步包存储 |
| Workmate.ShareServer | 独立的限时分享服务 |

## 邮件任务的调用顺序

[派发器](../src/Workmate.App/AiWorkBuddyDispatch.cs)先绑定本地编号、账号和 GUID。插件按账号查找同一 GUID，缺少记录时使用 `now` 调度。客户端接收任务后自行执行。查询详情时，Workmate 以绑定的账号读取实际运行记录，下载时由插件校验文件归属。

扩展插件时在契约层声明输入输出，在实现层处理目标客户端的数据格式。对账号缺失、目标客户端未启动、同一 GUID 重试和非法文件路径分别测试。参考 [插件测试](../tests/Workmate.App.Tests/WorkBuddyPluginTests.cs)。
