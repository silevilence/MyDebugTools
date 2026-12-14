# 桌面工作区与首次使用体验 · 进度

Status: ready-for-agent

2026-11-24 已实施 20 张工单。发布版的窗口、系统剪贴板、样例调用数和服务实收结果见[统一验收记录](acceptance.md)。三名独立 Agent 的四卡结果和一次新参与者专项复验见[试用记录](agent-trials.md)。

- [x] [逐页走查、严重度与发布版截图](audit.md)
- [x] [修改规格、用户故事、桌面验收旅程与首次使用者任务卡](spec.md)
- [x] 已与用户确认验收入口：真实桌面窗口、Windows UI 自动化与系统剪贴板，另以首次使用者独立完成任务核验引导。

| 需求项 | 实施进度 | 对应验收旅程 |
| --- | --- | --- |
| 首页、导航、任务发现与草稿连续性 | 完成 | A、I |
| 调试目标、上下文带入与运行时提示 | 完成 | B、H |
| 插件管理、扩展、重载与采集确认 | 完成 | E、G、H |
| DLL 导出、签名、调用结果与代码生成 | 完成 | C、H |
| DLL 依赖树、图、搜索顺序与未解析原因 | 完成 | D、H |
| API 监控准备、运行与会话回看 | 完成 | E、H |
| HTTP 请求、正文、接口定义、响应与请求日志 | 完成 | F、H |
| 诊断复制、脱敏和剪贴板失败回退 | 完成 | H |
| 共用视觉样式、主题、窗口尺寸与键盘路径 | 完成 | I |
| 全部插件表格、界面提供方与扩展层级 | 完成 | G、J |
| 外部 ZIP 加载、换版、卸载与开发目录解除关联 | 完成 | G、K |
| 主工作区、停靠、浮动、视图菜单和布局恢复 | 完成 | I、L |
| 连续操作中的草稿、选择、结果归属与对照 | 完成 | C–F、M |
| 发布版回归与首次使用者任务 | 完成 | A–M、四张任务卡 |

## 实施工单

- [x] 20 张工单的拆分和前置关系已经确认，已发布到本地任务目录。

每张界面工单按[规格](spec.md)的「视觉、布局与反馈」验收，覆盖本页的视觉层级、窄窗、键盘操作及真实桌面入口。实施或验收进度变动时同步更新本表。

| 工单 | 前置工单 | 实施进度 |
| --- | --- | --- |
| [0005-01 从首页开始调试任务](issues/01-task-home.md) | 无 | 完成 |
| [0005-02 选择调试目标并反馈错误](issues/02-target-feedback.md) | 无 | 完成 |
| [0005-03 用表格管理全部插件](issues/03-plugin-table.md) | 无 | 完成 |
| [0005-04 按界面展开插件关系](issues/04-plugin-relations.md) | 03 | 完成 |
| [0005-05 从 ZIP 加载外部插件](issues/05-load-plugin-zip.md) | 03 | 完成 |
| [0005-06 更换外部插件版本](issues/06-replace-plugin-zip.md) | 05 | 完成 |
| [0005-07 卸载外部包与解除目录关联](issues/07-remove-external-plugin.md) | 05 | 完成 |
| [0005-08 停靠、浮动与找回真实插件面板](issues/08-dock-plugin-panels.md) | 无 | 完成 |
| [0005-09 保存并恢复工作区布局](issues/09-restore-dock-layout.md) | 08 | 完成 |
| [0005-10 查找导出并保住签名草稿](issues/10-export-signature-drafts.md) | 无 | 完成 |
| [0005-11 按签名调用并核对结果](issues/11-call-and-read-results.md) | 10 | 完成 |
| [0005-12 按可见预览复制和导出代码](issues/12-copy-binding-preview.md) | 无 | 完成 |
| [0005-13 从缺失依赖追到引用方](issues/13-trace-missing-dependency.md) | 无 | 完成 |
| [0005-14 选好函数和目标再开始监控](issues/14-prepare-api-monitor.md) | 无 | 完成 |
| [0005-15 持续阅读、筛选和回看采集记录](issues/15-read-monitor-session.md) | 无 | 完成 |
| [0005-16 编辑并发送一次 HTTP 请求](issues/16-compose-http-request.md) | 无 | 完成 |
| [0005-17 在定义、草稿与请求日志间切换](issues/17-preserve-http-drafts.md) | 无 | 完成 |
| [0005-18 在 Dock 中对照输入与结果](issues/18-dock-debug-results.md) | 08 | 完成 |
| [0005-19 从各工具复制可用的错误报告](issues/19-copy-tool-diagnostics.md) | 02 | 完成 |
| [0005-20 发布版回归与首次使用者验收](issues/20-desktop-acceptance.md) | 01–19 | 完成 |

## 验收记录

- [x] 2026-11-21 保存[改版前走查与截图](audit.md)。
- [x] 2026-11-24 完成 54 项解决方案测试、发布版 Windows UI 自动化、隔离系统剪贴板与真实鼠标验证。见[验收与截图](acceptance.md)。
- [x] 三名无项目上下文的 Agent 独立走完任务卡。HTTP 卡首次复制遇到的环境问题、原参与者复验及新增盲测者的实际粘贴文本均单独登记。见[任务卡记录](agent-trials.md)。

- [x] 2026-12-02 [全工作区界面复审与优化](issues/21-workspace-polish.md)
- [x] 2026-12-02 [宿主启动优化、插件详情与图标](issues/22-startup-and-plugin-details.md)。首次启动的输入法停顿已定位，仍可复现。

- [x] 2026-12-14 [目录选择、空分栏与窗口开关](issues/23-workspace-controls.md) 已完成。视图与布局菜单分开。目标选择的后续改动见 24。

- [x] 2026-12-14 [在工具内选择目标](issues/24-local-targets.md) 已完成，发布版已验证 DLL 工作台和监控页。

- [x] 2026-12-14 [手动切换主题](issues/25-theme-selection.md) 已完成，已验证即时切换、草稿保留、重启恢复和窄窗入口。
