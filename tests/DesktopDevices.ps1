# Uses only the isolated desktop profile and the developer SDK connection.
function Check-Devices {
    $profilePath = Join-Path $work.FullName 'MyDebugTools'
    for ($n=0; $n -lt 40 -and !(Test-Path "$profilePath/developer.json"); $n++) { Start-Sleep -Milliseconds 100 }
    $settings = Get-Content -Raw "$profilePath/developer.json" | ConvertFrom-Json
    $config = @{mcpServers=@{MyDebugTools=@{url="http://127.0.0.1:$($settings.Port)/mcp/";headers=@{Authorization="Bearer $($settings.Token)"}}}} | ConvertTo-Json -Depth 6
    $client = Connect-Client $config
    $peer = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    $probe = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    $endpoint = $probe.Client.LocalEndPoint
    $probe.Dispose()
    function Check-Reading($expected) {
        Start-Sleep -Milliseconds 250
        [void]$peer.Send([byte[]]@(0,255),2,$endpoint)
        $packet = $peer.ReceiveAsync().WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
        if ([Text.Encoding]::ASCII.GetString($packet.Buffer) -ne $expected -or $peer.Client.Poll(100000,[Net.Sockets.SelectMode]::SelectRead)) {
            throw "Incorrect or repeated reading, expected $expected"
        }
    }
    try {
        $guide = Result (Send-Tool 'read_documentation' @{})
        if (!$guide.Contains('Temperature.Plugin')) { throw 'Missing protocol docs' }
        if ($MeterOnly) {
            . "$PSScriptRoot/DesktopMeter.ps1"
            Check-Meter
            return
        }
        $devices = @(@{Name='测试温度计';Id='thermometer';Mode='UDP';UdpPort=[string]$endpoint.Port;Protocol='example.temperature.celsius'})
        [IO.File]::WriteAllText("$profilePath/devices.json",(ConvertTo-Json -InputObject $devices))
        Invoke-Control '启用 工作台'
        [void](Wait-Element '工作台 · 已启用' $label)
        Open-Workbench
        Set-Text '保留设备调试草稿'
        Invoke-Control '首页' $menuItem
        Invoke-Control '启用并打开模拟设备'
        [void](Wait-Element '新建设备' $button)
        $meta = Result (Send-Tool 'get_interface' @{id='devices'}) | ConvertFrom-Json
        if ($meta.points[0].kind -ne 'simulationProtocol') {throw 'Missing extension'}
        $output = Join-Path $work.FullName 'Temperature'
        Build-Sample Temperature $output '--configuration=Release'
        foreach ($round in 1,2,3) {
            if ($round -gt 1) { Build-Sample Temperature $output '--configuration=Release' }
            $pending = Send-Tool 'install_temporary' @{directory=$output}
            Choose '确认加载临时插件' $output '确认加载此快照'
            if ($round -gt 1) { Choose '关闭模拟设备并切换' '测试温度计' '关闭设备并切换' }
            [void](Result $pending)
            Invoke-Control '升温'
            [void](Wait-Element "$($round+20) °C" $label)
            (Wait-DevicePower '开启' '测试温度计').Toggle()
            Check-Reading ($round+20)
            if ($round -eq 1) {
                $pending = Send-Tool 'uninstall_temporary' @{id='example.temperature'}
                Choose '关闭模拟设备并切换' '测试温度计' '取消，继续运行'
                if ((Result $pending) -notmatch '取消') {throw 'Expected cancel'}
                Check-Reading 21
            }
        }
        $pending = Send-Tool 'uninstall_temporary' @{id='example.temperature'}
        Choose '关闭模拟设备并切换' '测试温度计' '关闭设备并切换'
        [void](Result $pending)
        Open-Workbench
        $draft = (Wait-Element '' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($draft -ne '保留设备调试草稿') {throw 'Draft lost'}
        Open-Manager
        Invoke-Control '检查卸载'
        [void](Wait-Element '已回收 3 个旧版本。仍待回收：无' $label)
        'PASS protocol metadata, FuncUI parameter edits, UDP replies, cancel, two replacements, unload, draft and collection'
    } finally {
        $peer.Dispose()
        $client.DisposeAsync().AsTask().GetAwaiter().GetResult()
    }
}

function Check-DeviceRestart {
    . "$PSScriptRoot/DesktopUx.ps1"
    Initialize-UxCapture
    $appProcess.Refresh()
    $dpi = [MyDebugTools.Tests.UxWindow]::GetDpiForWindow($appProcess.MainWindowHandle)
    $value = [Windows.Automation.ValuePattern]::Pattern
    $probe = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    $endpoint = $probe.Client.LocalEndPoint
    $probe.Dispose()
    Invoke-Control '启用并打开模拟设备'
    Invoke-Control '新建设备'
    function Select-ConnectionMode($mode) {
        $box = Wait-Element '通信方式' ([Windows.Automation.ControlType]::ComboBox)
        $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        (Wait-Element $mode ([Windows.Automation.ControlType]::ListItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Select-ConnectionMode 'TCP 服务端'
    [void](Wait-Element '监听端口' $edit)
    Select-ConnectionMode 'TCP 客户端'
    [void](Wait-Element '远端主机' $edit)
    Select-ConnectionMode '串口'
    [void](Wait-Element '停止位' ([Windows.Automation.ControlType]::ComboBox))
    [void](Wait-Element '未选择串口 · 9600 波特' $label)
    Snapshot 'devices-serial'
    Select-ConnectionMode 'UDP'
    (Wait-Element '设备名称' $edit).GetCurrentPattern($value).SetValue('重启试验')
    (Wait-Element '本地端口' $edit).GetCurrentPattern($value).SetValue([string]$endpoint.Port)
    Start-Sleep -Milliseconds 300
    (Wait-DevicePower '开启' '重启试验').Toggle()
    [void](Wait-DevicePower '关闭' '重启试验')
    $peer = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    try {
        [void]$peer.Send([byte[]]@(0,255),2,$endpoint)
        if ($peer.Client.Poll(250000,[Net.Sockets.SelectMode]::SelectRead)) { throw 'Unexpected UDP reply' }
        [void](Wait-Element '1/2000 条 · 已移除旧记录 0 条' $label)
        Invoke-Control '暂停跟随'
        Invoke-Control '显示文本'
        [void](Wait-Element '恢复跟随' $button)
        Invoke-Control '显示十六进制'
        Invoke-Control '恢复跟随'
        Snapshot 'devices'
        Resize-TestWindow 680 530
        [void](Wait-Element '新建设备' $button)
        Start-Sleep -Milliseconds 400
        Snapshot 'devices-small'
        Resize-TestWindow 1020 680
        Invoke-Control '复制'
        [void](Wait-DevicePower '开启' '重启试验 副本')
        Invoke-Control '删除'
        Invoke-Control '确认删除'
        [void](Wait-DevicePower '关闭' '重启试验')
        Start-Sleep -Milliseconds 350
        $errors = $appProcess.StandardError.ReadToEndAsync()
        $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
        if (!$appProcess.WaitForExit(10000)) {throw "Desktop did not close, responding=$($appProcess.Responding)"}
        if ($appProcess.ExitCode) {throw $errors.Result}
        Start-Desktop
        [void](Wait-DevicePower '开启' '重启试验')
        if ((Wait-Element '设备名称' $edit).GetCurrentPattern($value).Current.Value -ne '重启试验') {throw 'Device name lost'}
        if ((Wait-Element '本地端口' $edit).GetCurrentPattern($value).Current.Value -ne $endpoint.Port) {throw 'Port lost'}
        [void](Wait-Element '0/2000 条 · 已移除旧记录 0 条' $label)
        $free = [Net.Sockets.UdpClient]::new($endpoint)
        $free.Dispose()
        'PASS desktop create, receive only, log display, narrow window, copy, delete, restart closed'
    } finally { $peer.Dispose() }
}
