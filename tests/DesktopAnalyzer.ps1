function Check-Analyzer {
    if ($env:MYDEBUGTOOLS_TEST_EVIDENCE) {
        . "$PSScriptRoot/DesktopUx.ps1"
        Initialize-UxCapture
        $dpi = [MyDebugTools.Tests.UxWindow]::GetDpiForWindow($window.Current.NativeWindowHandle)
        Resize-TestWindow 1120 930
    }
    Invoke-Control '启用并打开协议解析'
    $editor = (Wait-Element '十六进制报文' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $sample = '68 39 02 50 79 08 13 68 11 04 33 32 35 33 D1 16'
    $editor.SetValue($sample)
    Invoke-Control '解析'
    [void](Wait-Element '0002FF00 · 当前反向有功电能数据块' $label)
    [void](Wait-Element '计算 D1 · 校验成功' $label)
    [void](Wait-Element '复制字段列表' $button)
    [void](Wait-Element '复制原文' $button)
    if ($env:MYDEBUGTOOLS_TEST_EVIDENCE) { Snapshot 'analyzer-fields' }
    Invoke-Control '地址域 39 02 50 79 08 13'
    [void](Wait-Element '已定位 · 字节 1–6 · 原文第 4 个字符' $label)
    $editor.SetValue($sample.Replace('D1','D0')+$sample)
    [void](Wait-Element '输入已修改，结果已过期。请重新解析。' $label)
    Invoke-Control '解析'
    Invoke-Control '成功 1'
    [void](Wait-Element '帧 2 · DL/T 645-2007 · 主站下行' $label)
    Invoke-Control '清空输入'
    if ($editor.Current.Value) { throw 'Clear failed' }
    function Select-Reader($name) {
        $picker = (Wait-Element '解析协议' ([Windows.Automation.ControlType]::ComboBox)).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $picker.Expand()
        (Wait-Element $name ([Windows.Automation.ControlType]::ListItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $picker.Collapse()
    }
    foreach ($case in @(
        @('IEC 62056-47（Wrapper）','000100100001000DC001C1000100002A0000FF0200'),
        @('IEC 62056-46（HDLC）','7EA0190321326FD8E6E600C001C1000100002A0000FF020012807E')
    )) {
        Select-Reader $case[0]
        $editor.SetValue($case[1]+$case[1])
        Invoke-Control '解析'
        [void](Wait-Element '成功 2' $button)
        [void](Wait-Element '复制 XML' $button)
    }
    Select-Reader 'IEC 62056-47（Wrapper）'
    $editor.SetValue("[10:03:04] COM1 RX 000100010010000CC402C1000000000100020500`n[10:03:05] COM1 RX 000100010010000DC402C1010000000200030004D2")
    Invoke-Control '解析'
    Invoke-Control '重组报文 1'
    [void](Wait-Element '复制重组 XML' $button)
    Invoke-Control '帧 2'
    [void](Wait-Element '帧 2 · IEC 62056-47（Wrapper） · 服务端应答' $label)
    $editor.SetValue('AA 2A')
    Open-Manager
    Invoke-Control '启用 工作台'
    Open-Workbench
    Set-Text '保留协议草稿'
    $dir = Join-Path $work.FullName 'PacketReader'
    foreach ($version in 1,2,3) {
        Open-Manager
        Build-Sample PacketReader $dir "-p:SampleRevision=$version"
        if ($version -eq 1) {
            Add-Directory $dir
            Invoke-Control '启用 字节探针'
        } else {
            Invoke-Control '重新加载 字节探针'
        }
        [void](Wait-Element '停用 字节探针' $button)
        Invoke-Control '协议解析' $menuItem
        Select-Reader '单字节'
        if ($editor.Current.Value -ne 'AA 2A') { throw 'Input lost on reload' }
        Invoke-Control '解析'
        [void](Wait-Element "v$version · 第 1 次 · 42" $label)
    }
    Select-Reader '单字节 XML'
    Invoke-Control '解析'
    [void](Wait-Element '复制 XML' $button)
    Open-Workbench
    if ((Wait-Element '' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne '保留协议草稿') { throw 'Draft lost' }
    Open-Manager
    Invoke-Control '停用 字节探针'
    [void](Wait-Element '启用 字节探针' $button)
    Invoke-Control '检查卸载'
    [void](Wait-Element '已回收 3 个旧版本。仍待回收：无' $label)
    'PASS 0013 · offline frames, mixed logs, XML, block reassembly, source navigation, stale results, reload twice, three old versions collected'
}
