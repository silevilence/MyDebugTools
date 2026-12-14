# 手动切换主题

Status: ready-for-agent

顶栏“主题”菜单可选跟随系统、浅色和深色。切换立即生效，保留打开的页面与输入，重启记住选择。首次使用默认跟随系统，Windows 高对比度优先。

## Comments

- 用应用级主题同步现有窗口和页面，偏好单独存放在 `%LOCALAPPDATA%\MyDebugTools\theme.txt`。配置缺失、无法读取或值无效时跟随系统。Windows 系统高对比度优先，保留用户选择。
- 复用已有 .NET 10、NuGet 缓存和本地样例。通过 Desktop.ps1 -ThemeOnly 从顶栏实际切换，采样发布版窗口截图，核对浅色、深色、切换前后 URL 不变、重启后恢复与系统相反的选择，以及 580×400 下切回跟随系统。未更改系统主题或启用系统高对比度。
- Desktop.ps1 -DependenciesOnly 验证依赖树和依赖图、停用与重启插件、两次重载后旧版本回收。依赖图在切换主题时重绘连线。
