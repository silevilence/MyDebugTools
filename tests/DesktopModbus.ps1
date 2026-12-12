function Check-Modbus {
    . "$PSScriptRoot/DesktopUx.ps1"
    Initialize-UxCapture
    $appProcess.Refresh()
    $dpi = [MyDebugTools.Tests.UxWindow]::GetDpiForWindow($appProcess.MainWindowHandle)
    $value = [Windows.Automation.ValuePattern]::Pattern
    $testDir = [IO.Directory]::CreateDirectory((Join-Path $work.FullName 'MyDebugTools')).FullName
    $probe = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    $endpoint = $probe.Client.LocalEndPoint
    $probe.Dispose()
    $devices = @(@{Name='温度仪表';Id='modbus-test';Mode='UDP';UdpPort=[string]$endpoint.Port;Protocol='devices.modbus'})
    [IO.File]::WriteAllText("$testDir/devices.json",(ConvertTo-Json -InputObject $devices))
    $peer = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    function Exchange-Modbus($request,$response) {
        $bytes = [Convert]::FromHexString($request)
        [void]$peer.Send($bytes,$bytes.Length,$endpoint)
        $received = $peer.ReceiveAsync().WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
        if ([Convert]::ToHexString($received.Buffer) -ne $response) {throw "Incorrect response for $request"}
    }
    function Choose-Reading($name,$option) {
        $box = (Wait-Element $name ([Windows.Automation.ControlType]::ComboBox)).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $box.Expand()
        (Wait-Element $option ([Windows.Automation.ControlType]::ListItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $box.Collapse()
    }
    function Set-Cell($name,$text) {
        $field = Wait-Element $name $edit
        $field.SetFocus()
        $field.GetCurrentPattern($value).SetValue($text)
        (Wait-Element '搜索名称' $edit).SetFocus()
    }
    function Assert-Cell($name,$text) {
        for ($j=0; $j -lt 16; $j++) {
            $actual = (Wait-Element $name $edit).GetCurrentPattern($value).Current.Value
            if ($actual -ceq $text) {return}
            Start-Sleep -Milliseconds 100
        }
        Snapshot 'modbus-failure'
        throw "$name expected $text, actual $actual"
    }
    function Check-Row($address) {
        (Wait-Element "选择地址 $address" ([Windows.Automation.ControlType]::CheckBox)).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    }
    try {
        Resize-TestWindow 1050 735
        Invoke-Control '启用并打开模拟设备'
        (Wait-DevicePower '开启' '温度仪表').Toggle()
        [void](Wait-DevicePower '关闭' '温度仪表')
        Invoke-Control '放大面板'
        Start-Sleep -Milliseconds 400
        Snapshot 'modbus-table'
        Set-Cell '当前值 2' '25'
        Assert-Cell '当前值 2' '25'
        [void](Wait-Element '保持寄存器 [0]  ·  UInt16  ·  当前 0' $label)
        Invoke-Control '监控地址 2'
        Exchange-Modbus '123400000006010300020001' '1234000000050103020019'
        $active = Wait-Element '名称 3' $edit
        $active.SetFocus()
        $active.GetCurrentPattern($value).SetValue('温度')
        foreach ($number in 28,32,27,30) {
            Start-Sleep -Milliseconds 350
            $frame = '12340000000601060002' + $number.ToString('X4')
            Exchange-Modbus $frame $frame
        }
        Assert-Cell '名称 3' '温度'
        (Wait-Element '搜索名称' $edit).SetFocus()
        [void](Wait-Element '最小 0    最大 32    变化 5 次' $label)
        Choose-Reading '类型 3' 'Float32'
        Choose-Reading '字节顺序 3' 'CDAB'
        Set-Cell '当前值 3' '23.5'
        Assert-Cell '当前值 3' '23.5'
        Exchange-Modbus '123400000006010300030002' '123400000007010304000041BC'
        Exchange-Modbus '12340000000601060002001F' '12340000000601060002001F'
        [void](Wait-Element '保持寄存器 [2]  ·  UInt16  ·  当前 31' $label)
        Snapshot 'modbus-pinned'
        Invoke-Control '监控地址 3'
        [void](Wait-Element '温度 [3–4]  ·  Float32 · CDAB  ·  当前 23.5' $label)
        Exchange-Modbus '12340000000B01100003000204CCCD41C4' '123400000006011000030002'
        [void](Wait-Element '最小 0    最大 24.6    变化 2 次' $label)
        Check-Row 0
        Check-Row 1
        Invoke-Control '批量修改'
        (Wait-Element '名称前缀' $edit).GetCurrentPattern($value).SetValue('偏差')
        Choose-Reading '批量类型' 'Int16'
        (Wait-Element '批量写入值' $edit).GetCurrentPattern($value).SetValue('-4')
        Snapshot 'modbus-batch'
        Invoke-Control '应用修改'
        Assert-Cell '当前值 1' '-4'
        Assert-Cell '名称 0' '偏差 1'
        Assert-Cell '当前值 2' '31'
        [void](Wait-Element '温度 [3–4]  ·  Float32 · CDAB  ·  当前 24.6' $label)
        Choose-Reading '显示范围' '仅已定义'
        [void](Wait-Element '共 3 项 · 已选 0' $label)
        Choose-Reading '显示范围' '仅非零值'
        [void](Wait-Element '共 4 项 · 已选 0' $label)
        (Wait-Element '搜索名称' $edit).GetCurrentPattern($value).SetValue('温度')
        [void](Wait-Element '共 1 项 · 已选 0' $label)
        (Wait-Element '寄存器地址' $edit).GetCurrentPattern($value).SetValue('65535')
        Invoke-Control '定位'
        Assert-Cell '当前值 65535' '0'
        (Wait-Element '寄存器地址' $edit).GetCurrentPattern($value).SetValue('0')
        Invoke-Control '定位'
        Assert-Cell '当前值 1' '-4'
        Snapshot 'modbus-mixed'
        Invoke-Control '恢复布局'
        [void](Wait-Element '放大面板' $button)
        Invoke-Control '收起曲线'
        Invoke-Control '收起日志'
        [void](Wait-Element '展开日志' $button)
        Snapshot 'modbus-collapsed'
        Invoke-Control '展开曲线'
        Invoke-Control '展开日志'
        [void](Wait-Element '收起日志' $button)
        Start-Sleep -Milliseconds 300
        Snapshot 'modbus-workspace'
        (Wait-DevicePower '关闭' '温度仪表').Toggle()
        [void](Wait-DevicePower '开启' '温度仪表')
        [void](Wait-Element '已关闭' $label)
        Start-Sleep -Milliseconds 300
        Snapshot 'modbus-off'
        $conflict = [Net.Sockets.UdpClient]::new($endpoint)
        try {
            (Wait-DevicePower '开启' '温度仪表').Toggle()
            [void](Wait-DevicePower '开启' '温度仪表')
            $labels = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$label))
            if (!($labels | Where-Object { $_.Current.Name -like '*开启失败*' })) {
                throw 'Missing bind failure on the device card'
            }
        } finally { $conflict.Dispose() }
        Invoke-Control '放大面板'
        (Wait-DevicePower '开启' '温度仪表').Toggle()
        [void](Wait-DevicePower '关闭' '温度仪表')
        (Wait-DevicePower '关闭' '温度仪表').Toggle()
        [void](Wait-DevicePower '开启' '温度仪表')
        'PASS mixed registers, batch, explicit monitor, CDAB Float32, atomic writes and device switches'
        Open-Manager
        (Wait-Element '查找插件' $edit).GetCurrentPattern($value).SetValue('devices')
        function Find-Switch($name) {
            $byName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
            for ($i=0; $i -lt 40; $i++) {
                $control = $window.FindFirst(4,$byName)
                if ($control -and $control.Current.IsEnabled) {return $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)}
                Start-Sleep -Milliseconds 100
            }
            throw "Missing $name"
        }
        Start-Sleep -Milliseconds 300
        (Find-Switch '模拟设备详情').Toggle()
        (Find-Switch '原路回显协议开关').Toggle()
        [void](Wait-Element '启用 原路回显' $button)
        [void](Wait-Element '停用 Modbus' $button)
        Snapshot 'modbus-plugins'
        (Find-Switch 'Modbus协议开关').Toggle()
        [void](Wait-Element '启用 Modbus' $button)
        Invoke-Control '启用 Modbus'
        [void](Wait-Element '停用 Modbus' $button)
        $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
        if (!$appProcess.WaitForExit(10000)) {throw 'Desktop did not close'}
        Start-Desktop
        Open-Manager
        [void](Wait-Element '启用 原路回显' $button)
        [void](Wait-Element '停用 Modbus' $button)
        Invoke-Control '模拟设备' $menuItem
        [void](Wait-DevicePower '开启' '温度仪表')
        Assert-Cell '当前值 1' '-4'
        [void](Wait-Element '温度 [3–4]  ·  Float32 · CDAB  ·  当前 24.6' $label)
        'PASS independent protocol switches, hot reactivation, restart with saved map and monitor'
    } finally { $peer.Dispose() }
}
