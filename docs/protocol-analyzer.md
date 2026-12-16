# 协议解析

从首页点“启用并打开协议解析”。选协议，粘贴十六进制报文，按 Ctrl+Enter。偏移从 0 开始，字符位置从 1 开始。点击数据查看原始范围，点击字节反查字段。原文未脱敏，复制前请核对分享范围。

## 扩展解析器

运行 `dotnet build samples/PacketReader`。在插件管理添加其 bin/Debug/net10.0 目录，启用“字节探针”。打开协议解析，选择“单字节”或“单字节 XML”，粘贴 `AA 2A AA 07`。两帧分别表示 42 和 7。字段版可自定义字段名。修改示例后覆盖编译，在插件管理点击重新加载。

[示例代码](../samples/PacketReader/Plugin.fs)通过 IParserRegistry.Register 注册 ProtocolParser。目标为 protocol.analyzer/parser，版本 1，MinVersion 和 MaxVersion 均包含端点。ID 必须唯一。每次分析调用一次 Begin，参数只含当前解析器声明的选项。闭包中的会话数据只在这次解析中使用，不要保留输入、密钥或设备引用。

ParseInput.Bytes 是整个只读输入，Offset 为本帧起点，Number 为序号。检查 Cancellation 并及时退出耗时工作。返回 Unknown 仅跳过一个未识别字节，工具归并相邻杂字节。NeedMore 将剩余内容标为残帧。Frame 从当前位置消费 Length 个字节，必须为正数。字段与诊断使用帧内相对偏移和正长度。XML 须为单根文档。涉及口令时先遮挡解释和父字段，再设置 Sensitive 提示复制风险。

## 解读结果

- DL/T 645-2007 的字段数据保留线上顺序，说明中列出减 33H 后的内容。常用值按标准目录和小端字段解释，未加载任何自定义表设置。
- IEC 62056-46 和 47 每帧一份 XML。Offset 是帧内字节偏移，Length 为字节数。SourceFrame 表示配对请求，SourceFrames 表示重组来源。跨帧结果没有单一原文范围。
- 展开“受保护报文（Suite 0）”，填发送方系统标题和两把临时测试密钥，选择“应用并验证”。双向报文的发送方标题通常不同，换方向时请使用对应标题。只有认证标签通过的帧才附加 Decrypted 节点。点击“清除临时参数”恢复无密钥视图。
- 登录协商和报文保护独立。工具不验证登录身份，不使用模拟表凭据，不检查或更新设备的防重放计数器。
