Status: ready-for-agent

# 05 将 47 Wrapper 的关联、GET 和释放报文逐帧转成 XML

## Parent

[0013 协议解析](../spec.md) · 用户故事 1–3、5、6、8

## What to build

复用 0012 的 Wrapper 与 LN 解码，让用户在工具内逐帧阅读关联、GET、应答和释放报文。通过共用扩展点注册 47，提供可独立复制和验证的 XML。

## Acceptance criteria

- [x] 无设备时选择 47，保留原文。解析父规格样例 B 的 Wrapper 帧，核对版本 1、源端口 16、目的端口 1、载荷长度 13。不推测网络端口或添加 HDLC 校验。
- [x] XML 中识别 GetRequestNormal、原始调用标识及优先级 `C1`、类 1、逻辑名 `0.0.42.0.0.255` 和属性 2。保留原始值与推导值的区别并可定位到对应字节。
- [x] 核对关联、释放、GET 正常与错误响应。单独返回值不推断对象和单位，确能配对时注明请求来源帧。未知或损坏载荷保留可信外层、原始内容和原因，不能把残片标成成功。
- [x] 连续粘贴两次同一帧，得到两份 XML，分别复制后可由通用 XML 解析器读成单根文档。自动化核对原始范围、转义及异常后的恢复。
- [x] 复用 0012 的本地对端样本，与 [Gurux Translator](https://www.gurux.fi/GXDLMSTranslatorHelp) 核对结构、含义和数值。记录样本和参考结果来源，离线重复解析不创建实际关联或发送报文。

## Blocked by

- [02 连续解析多帧并定位坏帧、杂字节和残帧](02-frame-stream.md)
- [0012/01](../../0012-iec62056-meter/issues/01-wrapper-read.md)
