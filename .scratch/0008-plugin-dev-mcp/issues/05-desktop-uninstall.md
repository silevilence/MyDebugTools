# 0008-05 在桌面卸载临时版

Status: ready-for-agent

从桌面插件管理卸载临时版，释放同 ID 或恢复原正式版启用偏好。无需 Agent 在线或重启，保留开发目录和采集确认。

## 验收

- [x] 原管理页只显示“通过 MCP 管理临时版”。添加卸载按钮，复用 MCP 的串行操作、采集确认和正式版恢复流程。同步更新宿主提供给开发者的文档。
- [x] `pwsh -NoProfile -File tests/Desktop.ps1 -Publish artifacts/workspace-fix/publish -HandoffOnly` 用本机 MCP 安装真实 F# 样例 v2，关闭服务，再从桌面卸载。保留编译目录，同一进程从清单加载同 ID 正式版 v1。
- [x] 已有正式版时，分别验证启用和停用状态恢复，已启用版本菜单只响应一次，工作台草稿保留。全程使用本机编译输出和缓存，无在线下载。
