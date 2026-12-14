# 0005-23 目录选择、空分栏与窗口开关

Status: ready-for-agent

添加目录留空时选择 plugin.json 并加载所在目录。关闭最后一个标签后回收空分栏，恢复旧布局时也清理。将目标选择收进首页，视图只保留窗口开关，另保留布局操作入口。

## 验收

- [x] 旧版关闭原始标签组后仍保存空标签组和分隔线。现在由剩余标签组接收新页签。用 `dotnet fsi --gui- --lib:artifacts/workspace-fix/publish tests/Workspace.fsx` 核对四个方向、移除插件、重开、重启和旧布局。
- [x] `tests/Desktop.ps1 -HandoffOnly` 核对视图仅含页面、开关生效、关闭后右侧内容填满、重开保留输入。首页可选进程，x86 与 x64 DLL 均可带入工作台。目录为空白时可取消选择，选中清单后自动启用。
- [x] `tests/Desktop.ps1 -FloatingOnly` 核对手填目录、浮动插件两次重载、卸载诊断、草稿、重启恢复和损坏布局回退。

两项桌面测试均使用 `-Publish artifacts/workspace-fix/publish`。构建使用 `--no-restore`，复用本地依赖、样例和运行时，无在线下载。
