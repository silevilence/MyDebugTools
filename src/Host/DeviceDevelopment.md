## 模拟协议开发

先从工作区打开“模拟设备”。用 `list_interfaces` 找到 `devices`，再用 `get_interface` 传入 `{"id":"devices"}`。应能在 `list_interface_details` 中找到相同的 `protocol` 扩展点，种类 `simulationProtocol`，版本 1。界面插件未启用时先在插件管理启用。通过 `list_plugins` 检查插件来源、正式或临时版本、生效状态及失配原因。

### 在空目录创建原路回显插件

使用 .NET 10 SDK。把下面三段分别保存为 External.fsproj、plugin.json、Plugin.fs。项目引用当前运行宿主的公开契约。移动宿主后重新读取本文。宿主共享 FSharp.Core、Avalonia 与契约程序集，私有依赖随输出交付。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Plugin.fs" />
    <None Include="plugin.json" CopyToOutputDirectory="PreserveNewest" />
    <Reference Include="MyDebugTools.Contracts" HintPath="{{contracts}}" Private="false" />
    <PackageReference Include="Avalonia" Version="12.1.1" />
    <PackageReference Include="Avalonia.FuncUI" Version="2.0.0" />
  </ItemGroup>
</Project>
```

```json
{"Id":"example.echo","Title":"外部回显","Assembly":"External.dll","EntryType":"External.Plugin","Version":"1.0"}
```

```fsharp
namespace External
open MyDebugTools.Contracts

type Plugin() =
    interface IDesktopPlugin with
        member _.Activate registry =
            (registry :?> IProtocolRegistry).Register {
                PageId="devices"; PointId="protocol"; MinVersion=1; MaxVersion=1
                Id="example.echo.binary"; Title="外部原路回显"
                Create=fun _ -> ProtocolInstance.create (fun input -> input.Reply input.Bytes)
            }
```

执行 `dotnet build -c Release`。用 `install_temporary` 传入 `{"directory":"C:\\Dev\\External\\bin\\Release\\net10.0"}`，换成实际绝对输出目录。在桌面核对插件 ID 和目录后确认。新建设备，选“外部原路回显”，开启后发送 00 FF，应只回一次 00 FF。插件 ID 与协议 ID 分别保持稳定，协议 ID 全局唯一。兼容区间包含上下界。

修改插件后可直接覆盖编译到原目录，再次调用安装。确认影响范围后，先关闭相关设备再替换。取消则保留当前通信。新版加载失败会尝试恢复旧快照，关闭的设备需手动开启。调用 `uninstall_temporary` 传入 `{"id":"example.echo"}` 可撤回临时版。原有正式版恢复原启用偏好。没有正式版时，选中该协议的设备保留设置，可重新装回或手动选“仅接收”。

### 设备、面板与连接

- 每台设备独享 Create 产生的实例。在界面线程创建实例和 Panel，面板可能因切页重建。业务状态放在实例中。Panel 只创建控件，启动定时器等工作放到 Start。关闭后仍能编辑，下一次开启复用实例。协议切换、设备删除或卸载时 Dispose 释放订阅。避免在静态变量里保存设备。
- Read 返回插件上次保存的字符串，首次为空。自行定义版本和校验。旧格式先解析再迁移，无法读取时在 Create 明确报错并保留原数据。界面线程调用 Save，捕获保存错误。值随设备明文导出，勿存凭据。Running 可决定哪些字段在运行期锁定。
- Start 在后台收到本次开启独有的 DeviceChannel。使用 Cancellation 取消定时任务，在 Stop 等待其退出。Stop 可重复经历多次开关。面板重建和 Dispose 时解除控件事件订阅，防止旧程序集被界面继续引用。Dispose 不应依赖界面线程。不得保存旧连接用于下一轮。后台更新控件用 Dispatcher.UIThread.Post，避免同步等待界面。
- Receive 返回 Task，同一连接按顺序等待处理完成。Bytes 是独立的本次数据数组，允许保留。跨连接与 ConnectionsChanged 可能并发，保护共享状态。Reply 只回复本次来源。主动发送从 channel.Peers() 取最新快照，按 Key 调用 channel.Send。发送失败会记日志并使任务失败，捕获异常后按业务决定是否继续。不可恢复的异常会结束对应通信。不要在回调中阻塞等待下一次接收。
- TCP 按连接交付字节块。例如果协议以 LF 结尾，按 Source.Key 各存一份缓冲。每次追加 Bytes，反复取出到 0A 为止的数据并保留尾部，设置合理上限。ConnectionsChanged 时按 Peers 移除断开连接的缓冲，Stop 时清空。重连后使用新 Key。发送 41 再发送 0A 42 0A，业务层应得到 A、B 两条。

| 通信方式 | 核对方法 |
| --- | --- |
| 串口 | 同一串口收发。设空闲间隔 100 ms，近距离发两字节，停 200 ms 再发一个，应收到两帧。间隔由窗口按可观测的接收时间判断。 |
| TCP Client | 用独立服务端断开再连接，旧回复应失败。仅向当前连接主动发送。未重连时检查自动重连和超时。 |
| TCP Server | 两个客户端分别发送 A 和 B。各收自己的原字节。按 Peers 中完整 Key 选择一条连接发送，另一端不应收到。 |
| UDP | 两个来源交错发送，Reply 回各自的来源。配置第三个默认目标后主动发送只到该目标。未配置时 Peers 为空，仍可回复。 |

### 自定义面板与周期上报

在另一个目录复用上面的项目，替换 plugin.json 和 Plugin.fs。以下示例用版本 1 的参数保存温度，运行中升降温立即生效。两台设备填不同默认目标可核对独立上报，关闭后上报停止。

```json
{"Id":"example.temperature","Title":"温度模拟示例","Assembly":"External.dll","EntryType":"Temperature.Plugin","Version":"1.0"}
```

```fsharp
{{temperature}}
```

### 为同一只模拟电表增加通信协议

启用“模拟设备”和“模拟电表”。在 devices 页面选择“模拟电表”，打开“电表设置”勾选需要同时使用的协议。扩展点为 devices/meterProtocol，版本 1，接收 MeterProtocol。开发者沿用上面的 External.fsproj，替换 plugin.json 和 Plugin.fs。

- 在普通插件的 Activate 中通过 IMeterProtocolRegistry 注册。Id 在所有电表协议间唯一，重载时保持稳定。版本不兼容时在插件管理中查看要求和实际版本。每台设备分别记住勾选项。
- Probe 接收本次设备的 MeterContext 和从当前帧头开始的非空字节。不能识别则返回 Unrecognized，前缀符合但字节不足返回 Incomplete。识别完整帧返回 Complete，带上本帧字节数和处理函数。按注册顺序只执行首个确认完整帧的函数，返回 Some 字节数组原路回复，返回 None 消耗该帧但不回复。多个协议可能检查同一段输入，写入等操作只能放在处理函数中。
- TCP 按连接保存不足 64 KiB 的半帧，串口与 UDP 在本次接收内处理。断线清理缓存。同一协议会处理不同电表和并发连接，不在插件静态变量保存表值，也不要保留输入和上下文。
- ReadValue 和 WriteValue 按 8 位十六进制标识读写共享值，其他协议可以把自己的地址映射到该标识。字节已按各字段配置排列，不含 645 的 33H 偏移。读取缺项返回 None。写入返回 Ok 或 Error，类型和长度校验通过才会更新。协议自己决定如何验证地址和写入权限。WritePassword 为启用校验时模拟用的权限与密码，不要填入真实凭据。

先在面板添加 00000000，填 12.34，保持小端。加载下方示例并同时勾选 DL/T 645-2007 和“总电能查询示例”。从同一端口发送单字节 3F 应收到 34 12 00 00。用 645 写入后再发 3F 可以核对更新后的值。

```json
{"Id":"example.meter.reader","Title":"外部电表读数示例","Assembly":"External.dll","EntryType":"MeterReader.Plugin","Version":"1.0"}
```

```fsharp
{{meterReader}}
```
