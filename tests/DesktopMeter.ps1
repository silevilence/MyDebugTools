# Runs in the isolated device MCP fixture. Never touch a real device or the clipboard.
function Check-Meter {
    . "$PSScriptRoot/DesktopUx.ps1"
    Initialize-UxCapture
    function Exchange-Meter($request,$expected) {
        $bytes = [Convert]::FromHexString($request)
        [void]$peer.Send($bytes,$bytes.Length,$endpoint)
        $reply = $peer.ReceiveAsync().WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
        if ([Convert]::ToHexString($reply.Buffer) -ne $expected -or $peer.Client.Poll(100000,[Net.Sockets.SelectMode]::SelectRead)) {
            throw "Incorrect or repeated response to $request"
        }
    }
    $value = [Windows.Automation.ValuePattern]::Pattern
    $devices = @(@{Name='电表 A';Id='meter-test';Mode='UDP';UdpPort=[string]$endpoint.Port})
    [IO.File]::WriteAllText("$profilePath/devices.json",(ConvertTo-Json -InputObject $devices))
    Invoke-Control '启用 工作台'
    [void](Wait-Element '工作台 · 已启用' $label)
    Open-Workbench
    Set-Text '电表测试草稿'
    Invoke-Control '首页' $menuItem
    Invoke-Control '启用并打开模拟设备'
    $picker = (Wait-Element '模拟协议' ([Windows.Automation.ControlType]::ComboBox)).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $picker.Expand()
    (Wait-Element '模拟电表' ([Windows.Automation.ControlType]::ListItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $picker.Collapse()
    Invoke-Control '放大面板'
    $meta = Result (Send-Tool 'get_interface' @{id='devices'}) | ConvertFrom-Json
    if ('meterProtocol' -notin $meta.points.kind) {throw 'Missing meter protocol extension'}
    Invoke-Control '电表设置'
    [void](Wait-Element '通信协议（可多选）' $label)
    function Switch-MeterProtocol($name) {
        (Wait-Element $name $checkbox).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    }
    Switch-MeterProtocol 'IEC 62056-46（HDLC）'
    Switch-MeterProtocol 'IEC 62056-47（Wrapper）'
    Switch-MeterProtocol 'DL/T 645-2007'
    [void](Wait-Element '写入时校验密码' $checkbox)
    [void](Wait-Element '接受带 FE 前缀的报文' $checkbox)
    Snapshot 'meter-settings'
    Invoke-Control '应用设置'
    [void](Wait-Element '已应用电表设置' $label)
    Invoke-Control '添加到标识表'
    [void](Wait-Element '请输入 8 位十六进制数据标识，例如 00000000。' $label)
    (Wait-Element '数据标识' $edit).GetCurrentPattern($value).SetValue('00000000')
    if ((Wait-Element '标识名称' $edit).GetCurrentPattern($value).Current.Value -ne '当前组合有功总电能') {throw 'Missing name'}
    (Wait-Element '字段值 1' $edit).GetCurrentPattern($value).SetValue('12.34')
    Invoke-Control '添加到标识表'
    Invoke-Control '编辑标识 00000000'
    Invoke-Control '保存修改'
    Invoke-Control '添加标识'
    (Wait-Element '数据标识' $edit).GetCurrentPattern($value).SetValue('00010000')
    (Wait-Element '字段值 1' $edit).GetCurrentPattern($value).SetValue('12.34')
    Invoke-Control '添加到标识表'
    [void](Wait-Element '共 2 个标识' $label)
    (Wait-DevicePower '开启' '电表 A').Toggle()
    [void](Wait-DevicePower '关闭' '电表 A')
    $aarq = '000100100001001F601DA109060760857405080101BE10040E01000000065F1F0400621E5DFFFF'
    $aare = '000100010010002B6129A109060760857405080101A203020100A305A103020100BE10040E0800065F1F040000101910000007'
    $get = '000100100001000DC001C100030100010800FF0200'
    Exchange-Meter $aarq $aare
    Exchange-Meter $get '0001000100100009C401C10005000004D2'
    Invoke-Control '编辑标识 00010000'
    (Wait-Element '字段值 1' $edit).GetCurrentPattern($value).SetValue('12.35')
    Invoke-Control '保存修改'
    Exchange-Meter $get '0001000100100009C401C10005000004D3'
    (Wait-DevicePower '关闭' '电表 A').Toggle()
    [void](Wait-DevicePower '开启' '电表 A')
    Invoke-Control '电表设置'
    Switch-MeterProtocol 'DL/T 645-2007'
    Invoke-Control '应用设置'
    Invoke-Control '删除标识 00010000'
    Invoke-Control '确认删除'
    Invoke-Control '查看曲线 00000000'
    [void](Wait-Element '当前组合有功总电能 [00000000]  ·  当前值 12.34' $label)
    Invoke-Control '添加标识'
    (Wait-Element '数据标识' $edit).GetCurrentPattern($value).SetValue('12345678')
    Invoke-Control '添加字段'
    [void](Wait-Element '报文中的字段按从上到下的顺序排列。' $label)
    (Wait-Element '字段值 2' $edit).GetCurrentPattern($value).SetValue('-1')
    Invoke-Control '添加到标识表'
    [void](Wait-Element '请检查字段 2。“-1”不符合 UInt16 格式。请输入 0 至 65535 的整数。' $label)
    (Wait-Element '字段值 2' $edit).GetCurrentPattern($value).SetValue('33')
    Invoke-Control '添加到标识表'
    [void](Wait-Element '共 2 个标识' $label)
    $tablePath = Join-Path $work.FullName 'values.json'
    Invoke-Control '导出标识表'
    Complete-NativeFileDialog $tablePath
    [void](Wait-Element '已导出 values.json' $label)
    $table = Get-Content -Raw -LiteralPath $tablePath | ConvertFrom-Json
    if ($table.Rows.Count -ne 2 -or $table.Rows[1].Values[1] -ne '33' -or $table.Options) { throw 'Incorrect meter table' }
    Invoke-Control '删除标识 12345678'
    Invoke-Control '确认删除'
    [void](Wait-Element '共 1 个标识' $label)
    Invoke-Control '导入标识表'
    Complete-NativeFileDialog $tablePath
    Invoke-Control '替换并导入'
    [void](Wait-Element '已导入 2 个标识' $label)
    [void](Wait-Element '查看曲线 12345678' $button)
    $output = Join-Path $work.FullName 'MeterReader'
    foreach ($round in 1,2,3) {
        Build-Sample MeterReader $output '--configuration=Release'
        $pending = Send-Tool 'install_temporary' @{directory=$output}
        Choose '确认加载临时插件' $output '确认加载此快照'
        if ($round -gt 1) { Choose '关闭模拟设备并切换' '电表 A' '关闭设备并切换' }
        [void](Result $pending)
        if ($round -eq 1) {
            Invoke-Control '电表设置'
            [void](Wait-Element '通信协议（可多选）' $label)
            (Wait-Element '总电能查询示例' $checkbox).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
            Invoke-Control '应用设置'
            [void](Wait-Element '已应用电表设置' $label)
        }
        (Wait-DevicePower '开启' '电表 A').Toggle()
        [void](Wait-DevicePower '关闭' '电表 A')
        if ($round -eq 1) {
            Exchange-Meter $aarq $aare
            Exchange-Meter '7EA0070321930F017E' '7EA02021037373988180140502008006020080070400000001080400000001CE6A7E'
            Exchange-Meter '6801000000000068110433333333B216' '6801000000000068910833333333674533334816'
            Exchange-Meter '68010000000000681410333333333333333333333333AB8967453916' '680100000000006894006516'
            [void](Wait-Element '当前组合有功总电能 [00000000]  ·  当前值 123456.78' $label)
            Snapshot 'meter'
        }
        Exchange-Meter '3F' '78563412'
    }
    $pending = Send-Tool 'uninstall_temporary' @{id='example.meter.reader'}
    Choose '关闭模拟设备并切换' '电表 A' '关闭设备并切换'
    [void](Result $pending)
    Invoke-Control '恢复布局'
    $fleetPath = Join-Path $work.FullName 'fleet.json'
    Invoke-Control '导出设置'
    Invoke-Control '导出所选'
    Complete-NativeFileDialog $fleetPath
    [void](Wait-Element '已导出 fleet.json' $label)
    Invoke-Control '复制'
    [void](Wait-DevicePower '开启' '电表 A 副本')
    Invoke-Control '导入设置'
    Complete-NativeFileDialog $fleetPath
    Invoke-Control '新增所选设备'
    [void](Wait-DevicePower '开启' '电表 A (1)')
    $saved = Get-Content -Raw "$profilePath/devices.json" | ConvertFrom-Json
    if ($saved.Count -ne 3) { throw 'Expected original, copy and import' }
    foreach ($device in $saved) {
        $meter = $device.'Settings:devices.meter' | ConvertFrom-Json
        if ('iec46' -notin $meter.Options.Enabled -or 'iec47' -notin $meter.Options.Enabled) { throw 'Lost IEC selection' }
    }
    Open-Workbench
    if ((Wait-Element '' $edit).GetCurrentPattern($value).Current.Value -ne '电表测试草稿') { throw 'Draft lost' }
    Open-Manager
    Invoke-Control '检查卸载'
    [void](Wait-Element '已回收 3 个旧版本。仍待回收：无' $label)
    'PASS meter panel, named DI, composite fields, trend, real UDP, shared plugin, two replacements, draft and collection'
}
