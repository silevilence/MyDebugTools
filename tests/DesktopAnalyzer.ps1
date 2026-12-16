function Check-Analyzer {
    Invoke-Control '启用并打开协议解析'
    $editor = (Wait-Element '十六进制报文' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $sample = '68 39 02 50 79 08 13 68 11 04 33 32 35 33 D1 16'
    $editor.SetValue($sample)
    Invoke-Control '解析'
    [void](Wait-Element '0002FF00 · 当前反向有功电能数据块' $label)
    [void](Wait-Element '计算 D1 · 校验成功' $label)
    [void](Wait-Element '复制字段列表' $button)
    [void](Wait-Element '复制原文' $button)
    Invoke-Control '地址域 39 02 50 79 08 13'
    [void](Wait-Element '已定位 · 字节 1–6 · 原文第 4 个字符' $label)
    $editor.SetValue($sample.Replace('D1','D0')+$sample)
    [void](Wait-Element '输入已修改，结果已过期。请重新解析。' $label)
    Invoke-Control '解析'
    Invoke-Control '成功 1'
    [void](Wait-Element '帧 2 · DL/T 645-2007 · 主站下行' $label)
    Invoke-Control '清空输入'
    if ($editor.Current.Value) { throw 'Clear failed' }
}
