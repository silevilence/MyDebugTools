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
            Invoke-Control '开启'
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
