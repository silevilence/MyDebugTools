Status: ready-for-agent

# 13 SET 分块和列表写入

## Parent

[0012 模拟电表](../spec.md) · 用户故事 13、15、17

## What to build

让主站通过两种帧格式写入分块值及列表，继续使用原 SET 的字段类型和授权规则。

## Acceptance criteria

- [x] 协商 SET 分块能力，逐块回送块号，收到完整值后提交一次。覆盖 HDLC 分帧、Wrapper 和 Suite 0。
- [x] 支持 SET 列表及列表首块，返回对应的逐项结果。报文损坏、数据未收齐时不修改值或曲线。
- [x] 检查权限、块号、调用标识、数据长度和关联边界。错序、重发、释放、重新关联及超时不会导致重复写入或混入其他会话。
- [x] 用独立 Gurux 对端和原始报文验证，补齐操作说明与验收记录。

## Blocked by

- [06 SET](06-set-values.md)、[08 时钟](08-meter-clock.md)、[11 Suite 0](11-suite0.md)
