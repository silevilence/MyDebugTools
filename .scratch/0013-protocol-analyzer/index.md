# 协议解析进度与验收清单

2026-12-15 已整理[功能需求](spec.md)并拆分为 10 个实现任务。2026-12-16 已完成 10 项实现和统一验收。详见[使用说明](../../docs/protocol-analyzer.md)和[验收记录](#验收记录)。

2026-12-16 已完成 UI/UX 原型 [prototype.html](prototype.html)：单文件、无解析器实现，全部帧与结果为固定演示数据（校验字节按真实算法预生成），覆盖全部用户故事的界面与交互。实现界面时以它为基准。

## 需求进度

- [x] 记录独立工具、通用解析扩展、645 字段列表、IEC 逐帧 XML 及协议复用范围。
- [x] 1. 从工具入口离线解析单帧和连续多帧，支持原文定位、错误诊断和复制。
- [x] 2. 复用 [0011](../0011-electric-meter/spec.md) 的 DL/T 645-2007 规则，按帧域、数据和说明展示双向报文。
- [x] 3. 复用 [0012](../0012-iec62056-meter/spec.md) 的 HDLC、Wrapper 和公共应用层，逐帧输出 XML。
- [x] 4. 通过有版本的协议解析扩展点接入第三方协议。
- [x] 5. 验证与模拟电表解码一致，且离线分析不产生副作用。
- [x] 6. [11 日志提帧](issues/11-log-input.md) 已通过三种协议、原文定位、规则与隔离剪贴板检查。
- [x] 7. [12 重组报文视图](issues/12-reassembled.md) 已通过 HDLC、GET、SET、两层重组及来源跳转检查。

## 实现任务

勾选表示已通过定向检查。01–04 不依赖 IEC 模拟电表。下表只列直接前置，带 `0012/` 的编号链接至对应的模拟电表任务。故事编号见[用户故事](spec.md#用户故事)。

| 任务 | 直接前置 | 用户故事 |
| --- | --- | --- |
| [x] [01 从工具入口解析并复制 645 读请求](issues/01-645-read.md) | 无 | 1–4、8、9 |
| [x] [02 连续解析多帧并定位坏帧、杂字节和残帧](issues/02-frame-stream.md) | [01](issues/01-645-read.md) | 1、3、6 |
| [x] [03 解析 645 读写、读地址及正常和异常应答](issues/03-645-messages.md) | [01](issues/01-645-read.md) | 2–4、6、8 |
| [x] [04 用外部插件接入非电表协议并验证重载和错误隔离](issues/04-parser-plugins.md) | [02](issues/02-frame-stream.md) | 1、3、6、9 |
| [x] [05 将 47 Wrapper 的关联、GET 和释放报文逐帧转成 XML](issues/05-wrapper-xml.md) | [02](issues/02-frame-stream.md)、[0012/01](../0012-iec62056-meter/issues/01-wrapper-read.md) | 1–3、5、6、8 |
| [x] [06 将 46 HDLC 链路帧和读表帧转成 XML 并与 47 对照](issues/06-hdlc-xml.md) | [05](issues/05-wrapper-xml.md)、[0012/02](../0012-iec62056-meter/issues/02-hdlc-read.md) | 2、3、5、6、8 |
| [x] [07 查看 HDLC 分段和应用层分块并核对重组来源](issues/07-segments-blocks.md) | [06](issues/06-hdlc-xml.md)、[0012/03](../0012-iec62056-meter/issues/03-obis-directory.md) | 1–3、5、6、8 |
| [x] [08 解析 SET、ACTION 及错误应答并验证不会改表](issues/08-set-action.md) | [06](issues/06-hdlc-xml.md)、[0012/07](../0012-iec62056-meter/issues/07-register-actions.md)、[0012/08](../0012-iec62056-meter/issues/08-meter-clock.md) | 2、3、5、6、8 |
| [x] [09 解析 LLS、HLS 认证交互和加密帧的可见字段](issues/09-authentication.md) | [06](issues/06-hdlc-xml.md)、[0012/10](../0012-iec62056-meter/issues/10-hls-gmac.md) | 2、5–8 |
| [x] [10 用临时测试密钥验证并解读 Suite 0 加密报文](issues/10-suite0-decode.md) | [08](issues/08-set-action.md)、[09](issues/09-authentication.md)、[0012/11](../0012-iec62056-meter/issues/11-suite0.md) | 2、5–8 |
| [x] [11 从任意格式的通信日志中按协议自动提取报文](issues/11-log-input.md) | 02、05、06 | 追加需求 6 |
| [x] [12 独立查看重组报文并反查来源帧](issues/12-reassembled.md) | 07、08、11 | 追加需求 7 |

## 验收清单

- [x] 未创建或开启模拟设备时，从正常工具入口粘贴解析。覆盖空白、换行、非法字符、半字节、相邻帧、重复帧、噪声、坏帧和残帧，核对原始位置与恢复结果。
- [x] 用规格样例 A 核对表号、控制位、减 33H 前后字节、标识、中文名称、长度和校验。另测 FE、读写应答、异常应答、未知标识和多字段值。
- [x] 用规格样例 B 和 Gurux Translator 交叉核对。逐份用通用 XML 解析器读取复制结果，核对不同外层及相同的 GET 内容。
- [x] 用 0012 的本地互通样本核对建链与断链、关联与释放、认证、GET、SET、ACTION、错误响应、连续分段和缺块。单独响应不虚构请求信息。
- [x] 核对加密帧在无密钥、正确测试参数、错误参数及被篡改时的结果。配置密钥不出现在 XML 和诊断中。
- [x] 用模拟电表的同一批样本核对值、类型及校验。解析写入、清零、移时和加密报文前后，设备值、曲线、端口、收发记录、认证状态及调用计数器均不变。
- [x] 用真实 F# 普通插件接入一个非电表协议，在 CordiSharp 作用域与 FuncUI 工具内验证注册、异常隔离、版本不匹配、停用和恢复。连续两轮覆盖编译和重载后操作只响应一次，原文与其他页面输入仍在，旧程序集可回收。
- [x] 记录所用样本、独立参考结果及资源来源，优先复用本机样本和已有缓存。

## 依赖

通用输入、扩展和 645 可单独验证。IEC 的协议复用及对端互通样本依赖 [0012 任务进度](../0012-iec62056-meter/index.md) 中相应能力，0012 已完成，复用本机 Gurux 缓存和互通样本。

## 验收记录

2026-12-16 在 Windows x64、.NET SDK 10.0.301 上验收。复用仓库的 0011 / 0012 测试、项目还原结果及本地 NuGet 缓存。新示例仅从本机包目录还原。未下载新资源。测试不连接现场设备，不在文档中记录临时密钥。

| 入口 | 实测结果 |
| --- | --- |
| [Windows UI 自动化](../../tests/DesktopAnalyzer.ps1) | 用独立 LOCALAPPDATA 从首页启用工具，不创建模拟设备。验证 A、定位地址、修改过期、错帧后选成功帧、清空、两种 IEC 的重复帧。插件管理添加 PacketReader，连续两次向同一目录覆盖编译并重新加载，v1、v2、v3 首次均只响应一次，原始输入及工作台草稿仍在。停用后检查卸载，已回收 3 个版本，无待回收项。 |
| [进程内剪贴板](../../tests/AnalyzerClipboard.fsx) | 对真实 FuncUI 页面触发复制按钮，读取隔离的 Avalonia 文本传输内容。核对选中帧、标识名称、口令遮挡和复制确认。46、47 各复制两帧，四份分别通过 XDocument.Parse。慢解析器取消后完成清理才退出，迟到结果未覆盖新帧。 |
| [解析契约](../../tests/Devices.Tests/Analyzer.fs) | 验证 645 读写、读地址、异常、FE、未知标识与功能、三相电压局部解码、混合空白、半字节、噪声和截断。插件异常、零进度、越界、非 XML、版本不匹配、重复 ID、工具停用及恢复分别验证。 |
| 互通与副作用 | 对照 [0011 读写示例](../../docs/electric-meter.md) 和 Dlt645.probe 的实际响应得到 12.34。重复离线分析后曲线值不变。对照 [0012 双向报文](../../tests/Devices.Tests/MeterInterop.fs)、[SET 分块](../../tests/Devices.Tests/SetBlocks.fs)、真实目录及 Gurux 主站。另建本机回环测试连接完成 HLS-SHA256 与 Suite 0，离线解析主站构造的写入和清零请求，比较配置、端口、收发计数、日志版本、双向计数器并在同一已认证连接读回，均未改变。 |
| 认证与保护 | Gurux 生成 LLS、HLS-AES、HLS-SHA256、HLS-GMAC 关联。用 0012 保护函数与已知明文核对 46、47 双向 GET、SET、ACTION。验证缺参、错误标题、错误密钥、非法格式、截断、标签篡改、重复分析。失败结果无解密结构。 |

样例 B 通过本机 Gurux.DLMS 9.0.2612.1401 的 GXDLMSTranslator.MessageToXml 交叉核对。两份均为 GetRequestNormal，调用字节 C1，对象类 0001，逻辑名原始值 00002A0000FF，属性 02。Gurux 此例显示 HDLC len="18"，工具按线上格式字 A0 19 展示低 11 位的值 25。HCS 为 6F D8，FCS 为 12 80。Wrapper 直接展示十进制端口 16、1 和载荷长度 13。

原型的分段演示中两段控制字同为 30，发送序号重复。按规格保留片段和诊断。成功路径用连续序号和中间 RR 验证，重组来源为帧 1、3。演示密钥不作为真实校验依据。

统一测试运行 `dotnet test MyDebugTools.slnx --no-restore`，172 项通过。另有 3 项 Python 发布测试通过。审核后新增 3 项回归，按影响范围复测，包含 IEC 与 SET 的 60 项、最终解析器和 645 的 20 项分别通过，两组有重叠。桌面构建零警告、零错误。Windows 自动化通过后关闭测试程序，后续界面调整用无窗口剪贴板脚本复测。

复测命令如下。

```powershell
dotnet build src/Desktop --no-restore
dotnet test tests/Devices.Tests --no-restore --filter FullyQualifiedName~AnalyzerTests
./tests/Desktop.ps1 -AnalyzerOnly -Publish src/Desktop/bin/Debug/net10.0/win-x64
dotnet fsi --gui- --lib:src/Desktop/bin/Debug/net10.0/win-x64 tests/AnalyzerClipboard.fsx
```

## 审核记录

对比 `e2269e7...0568e10`，以下问题在 `d3110b7` 修复并验证。

### Standards

- 项目约定涉及 FuncUI、插件停用和恢复。表头改为 FuncUI，移除解析器时等待工作线程结束，其他解析器的输入和结果不再跟着清空。工具停用期间保留三个内置 ID。
- 两处维护风险分别是重组与单帧状态处理不一致，以及通过显示字符串识别 HLS。现在统一检查应用层诊断，并用请求类型记录来源、列表模式与认证语义。

### Spec

- 样例 A 长度 04 改为 14 时，下一帧曾被误吞。校验失败时重新核对后续可靠帧界。
- 分段保护报文曾漏报认证失败，GET 列表分块曾按单值解释。现在传播内层状态并区分单值和列表。
- 空的关联上下文曾被接受，外部解析器也可能先占内置 ID。已增加格式验证与反序注册回归。

规范轴 5 项，优先问题为停用时后台工作可能未结束。需求轴 5 项，优先问题为 645 错误长度吞帧。两轴有重叠，均已处理。
