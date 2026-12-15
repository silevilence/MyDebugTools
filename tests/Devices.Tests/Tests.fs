module DeviceTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open MyDebugTools.Devices
open Xunit

let local port = IPEndPoint(IPAddress.Loopback, port)
let portOf (udp: UdpClient) = (udp.Client.LocalEndPoint :?> IPEndPoint).Port
let freePort () =
    use probe = new UdpClient(local 0)
    portOf probe

let path () = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "devices.json")
let wait f = Assert.True(SpinWait.SpinUntil(Func<bool>(f), 4000), "等待设备超时")

[<Fact>]
let ``仅接收保留每个 UDP 数据报，重启不打开设备`` () = task {
    let file = path()
    use page = new Fleet(file)
    let d = page.Add "读卡器"
    let port = freePort()
    d.Set("UdpPort", string port)
    d.Open()
    use sender = new UdpClient(local 0)
    let bytes = [|0uy;255uy|]
    sender.Send(bytes, local port) |> ignore
    wait (fun () -> d.Received = 1L)
    Assert.Equal<byte>(bytes, d.Logs |> Array.last |> _.Bytes)
    Assert.False(sender.Client.Poll(50000,SelectMode.SelectRead))
    do! d.Close()
    use again = new Fleet(file)
    let saved = Assert.Single again.Devices
    Assert.Equal(string port, saved.Get "UdpPort")
    Assert.False saved.Running
    use other = new UdpClient(local port)
    return ()
}

[<Fact>]
let ``副本独立，资源冲突仅在开启时拦截`` () = task {
    use page = new Fleet(path())
    let a = page.Add "原机"
    a.Set("UdpPort",string(freePort()))
    a.Open()
    let b = page.Copy a
    Assert.NotEqual<string>(a.Id,b.Id)
    b.Set("UdpAddress","0.0.0.0")
    let err = Assert.Throws<InvalidOperationException>(fun () -> b.Open())
    Assert.Contains("原机",err.Message)
    Assert.True(a.Running && not b.Running)
    do! page.Delete a
    b.Open()
    Assert.True b.Running
}

let receive (udp:UdpClient) = udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds 3.)

[<Fact>]
let ``回显保持每次数据报来源`` () = task {
    use page = new Fleet(path())
    let d = page.Add "回显"
    let port = freePort()
    d.Set("UdpPort",string port)
    d.Set("Protocol",Echo.definition.Id)
    d.Open()
    use a = new UdpClient(local 0)
    use b = new UdpClient(local 0)
    a.Send([|0uy;255uy|],local port) |> ignore
    b.Send([|2uy|],local port) |> ignore
    let! x = receive a
    let! y = receive b
    Assert.Equal<byte>([|0uy;255uy|],x.Buffer)
    Assert.Equal<byte>([|2uy|],y.Buffer)
    Assert.Equal(port,x.RemoteEndPoint.Port)
    do! d.Close()
    Assert.Equal(2L,d.Sent)
}

open MyDebugTools.Contracts

[<Fact>]
let ``主动发送仅限默认目标，过期的回复失效`` () = task {
    let first = TaskCompletionSource<DeviceInput>()
    let test = { Echo.definition with Create=fun _ -> ProtocolInstance.create (fun input -> first.TrySetResult input |> ignore; Task.CompletedTask) }
    use page = new Fleet(path(),fun () -> [|test|])
    let d = page.Add "温度"
    let port = freePort()
    use a = new UdpClient(local 0)
    use b = new UdpClient(local 0)
    d.Set("Protocol",test.Id)
    d.Set("UdpPort",string port)
    d.Set("Target","127.0.0.1")
    d.Set("TargetPort",string(portOf b))
    d.Open()
    a.Send([|4uy|],local port) |> ignore
    let! input = first.Task.WaitAsync(TimeSpan.FromSeconds 3.)
    let peer = Assert.Single(input.Channel.Peers())
    do! input.Channel.Send peer.Key [|5uy|]
    let! got = receive b
    Assert.Equal<byte>([|5uy|],got.Buffer)
    do! d.Close()
    d.Open()
    let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> input.Reply [|1uy|])
    Assert.False(a.Client.Poll(50000,SelectMode.SelectRead))
}

[<Fact>]
let ``日志导出保留原始字节，清空只影响选定设备`` () = task {
    use page = new Fleet(path())
    let d = page.Add "日志"
    let port = freePort()
    d.Set("UdpPort",string port)
    d.Open()
    use source = new UdpClient(local 0)
    source.Send([|0uy;255uy|],local port) |> ignore
    wait (fun () -> d.Received=1L)
    do! d.Close()
    Assert.Contains("00FF",d.ExportLog())
    d.ClearLog()
    Assert.Empty d.Logs
    Assert.Equal(1L,d.Received)
}

[<Fact>]
let ``串口对按空闲间隔分帧并原路回显`` () = task {
    match Environment.GetEnvironmentVariable "DEVICE_SERIAL_PAIR" with
    | null -> ()
    | pair ->
        let ports = pair.Split(',')
        use page = new Fleet(path())
        let d = page.Add "串口 A"
        d.Set("Mode","串口")
        d.Set("Port",ports[0])
        d.Set("Gap","120")
        d.Set("Protocol",Echo.definition.Id)
        use peer = new Ports.SerialPort(ports[1],9600,ReadTimeout=2000)
        peer.Open()
        d.Open()
        let b = page.Copy d
        Assert.Throws<InvalidOperationException>(fun () -> b.Open()) |> ignore
        peer.Write([|0uy|],0,1)
        do! Task.Delay 10
        peer.Write([|255uy|],0,1)
        wait (fun () -> d.Received=1L)
        Assert.Equal(0,peer.ReadByte())
        Assert.Equal(255,peer.ReadByte())
        peer.Write([|5uy|],0,1)
        Assert.Equal(5,peer.ReadByte())
        Assert.Equal(2L,d.Received)
        do! d.Close()
        b.Open()
}

let tcpPort () =
    use listener = new TcpListener(local 0)
    listener.Start()
    (listener.LocalEndpoint :?> IPEndPoint).Port

let accept (listener:TcpListener) = listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds 4.)

let echo (client:TcpClient) (bytes:byte[]) = task {
    let stream = client.GetStream()
    do! stream.WriteAsync bytes
    let result = Array.zeroCreate bytes.Length
    do! stream.ReadExactlyAsync(result.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds 3.)
    Assert.Equal<byte>(bytes,result)
}

[<Fact>]
let ``TCP 客户端从首次失败重连，手动关闭取消后续重试`` () = task {
    use page = new Fleet(path())
    let d = page.Add "客户端"
    let port = tcpPort()
    d.Set("Mode","TCP Client")
    d.Set("RemotePort",string port)
    d.Set("Retry","开")
    d.Set("Interval","100")
    d.Set("Protocol",Echo.definition.Id)
    d.Open()
    wait (fun () -> d.State.Contains "重连")
    use listener = new TcpListener(local port)
    listener.Start()
    use! first = accept listener
    do! echo first [|0uy;1uy|]
    first.Close()
    use! second = accept listener
    do! echo second [|255uy|]
    do! d.Close()
    do! Task.Delay 250
    Assert.False(listener.Pending())
}

[<Fact>]
let ``服务端列出连接，定向发送不广播，断线后拒绝旧标识`` () = task {
    let ready = TaskCompletionSource<DeviceChannel>()
    let create _ =
        { ProtocolInstance.create (fun input -> input.Reply input.Bytes) with
            Start=fun channel -> ready.SetResult channel }
    let p = {Echo.definition with Create=create}
    use page = new Fleet(path(),fun () -> [|p|])
    let d = page.Add "服务端"
    let port = tcpPort()
    d.Set("Mode","TCP Server")
    d.Set("ListenPort",string port)
    d.Set("Protocol",p.Id)
    d.Open()
    use a = new TcpClient()
    use b = new TcpClient()
    do! a.ConnectAsync(IPAddress.Loopback,port)
    do! b.ConnectAsync(IPAddress.Loopback,port)
    let! ch = ready.Task.WaitAsync(TimeSpan.FromSeconds 2.)
    wait (fun () -> ch.Peers().Length=2)
    let! _ = Task.WhenAll(echo a [|0uy|],echo b [|255uy|])
    let key = (ch.Peers() |> Array.find (fun p -> p.Address.StartsWith(string (local (a.Client.LocalEndPoint :?> IPEndPoint).Port)+" "))).Key
    do! ch.Send key [|3uy|]
    a.ReceiveTimeout <- 2000
    Assert.Equal(3,a.GetStream().ReadByte())
    Assert.False(b.Client.Poll(50000,SelectMode.SelectRead))
    a.Close()
    wait (fun () -> ch.Peers().Length=1)
    let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> ch.Send key [|4uy|])
    do! echo b [|6uy|]
    do! d.Close()
}

[<Fact>]
let ``面板和运行实例共用参数，副本独立并可恢复`` () =
    let file = path()
    let editors = ResizeArray<ProtocolSettings>()
    let create settings =
        editors.Add settings
        ProtocolInstance.create (fun _ -> Task.CompletedTask)
    let p = { Echo.definition with Id="sample.temperature"; Create=create }
    let protocols () = [|p|]
    use page = new Fleet(file,protocols)
    let a = page.Add "仪表"
    a.Set("Protocol",p.Id)
    a.Panel() |> ignore
    editors[0].Save "v1:21"
    let b = page.Copy a
    b.Panel() |> ignore
    Assert.Equal("v1:21",editors[1].Read())
    editors[1].Save "v1:30"
    Assert.Equal("v1:21",editors[0].Read())
    use restored = new Fleet(file,protocols)
    restored.Devices[1].Panel() |> ignore
    Assert.Equal("v1:30",editors[2].Read())
    use missing = new Fleet(file)
    Assert.Throws<InvalidOperationException>(fun () -> missing.Devices[0].Open()) |> ignore

[<Fact>]
let ``导入预览不覆盖重名设备，保留缺失协议的原始设置`` () =
    use page = new Fleet(path())
    let d = page.Add "仪表"
    d.Set("Protocol","missing")
    d.Set("Settings:missing","v8:77")
    let json = page.Export [|d;d|]
    let plan = page.Preview json
    Assert.Single page.Devices |> ignore
    Assert.True(plan[0].Name <> d.Name && plan[0].Name<>plan[1].Name)
    Assert.Contains("不可用",plan[0].Description)
    page.Import [|plan[1]|]
    let copy = page.Devices[1]
    Assert.False copy.Running
    Assert.NotEqual<string>(d.Id,copy.Id)
    Assert.Equal("v8:77",copy.Get "Settings:missing")
    let invalid = Assert.Throws<InvalidOperationException>(fun () -> page.Preview("broken") |> ignore)
    Assert.Contains("请检查 JSON 格式",invalid.Message)
    Assert.Equal(2,page.Devices.Length)

[<Fact>]
let ``协议停止失败后可以重试，不误报已关闭`` () = task {
    let mutable calls = 0
    let create _ =
        { ProtocolInstance.create (fun _ -> Task.CompletedTask) with
            Stop=fun () ->
                calls <- calls+1
                if calls=1 then invalidOp "停止失败"
                Task.CompletedTask }
    let protocol = {Echo.definition with Create=create}
    use page = new Fleet(path(),fun () -> [|protocol|])
    let d = page.Add "异常"
    d.Set("Protocol",protocol.Id)
    d.Set("UdpPort",string(freePort()))
    d.Open()
    let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> d.Close())
    Assert.True d.Running
    do! d.Close()
    Assert.False d.Running
    Assert.Equal(2,calls)
}

[<Fact>]
let ``混合配置导入后全部关闭，TCP 和 UDP 可同号并行`` () = task {
    use source = new Fleet(path())
    // A free TCP port can already be taken by an unrelated UDP service.
    let port =
        Seq.init 32 (fun _ -> tcpPort())
        |> Seq.find (fun n ->
            try
                use probe = new UdpClient(AddressFamily.InterNetwork, ExclusiveAddressUse=true)
                probe.Client.Bind(local n)
                true
            with :? SocketException -> false)
    for mode in ["UDP";"TCP Server";"TCP Client";"串口"] do
        let d = source.Add mode
        d.Set("Mode",mode)
        d.Set("ListenPort",string port)
        d.Set("UdpPort",string port)
        d.Set("RemotePort",string port)
        d.Set("Port","COM1")
        if mode<>"TCP Client" then d.Set("Protocol",Echo.definition.Id)
    let file = path()
    use page = new Fleet(file)
    page.Import(page.Preview(source.Export source.Devices))
    let devices = page.Devices
    Assert.Equal(4,devices.Length)
    devices[0].Open()
    devices[1].Open()
    devices[2].Open()
    let other = page.Copy devices[2]
    other.Open()
    wait (fun () -> devices[1].Peers.Length=2)
    use peer = new UdpClient(local 0)
    peer.Send([|42uy|],local port) |> ignore
    let! got = receive peer
    Assert.Equal<byte>([|42uy|],got.Buffer)
    do! devices[0].Close()
    Assert.Equal(2,devices[1].Peers.Length)
    use again = new Fleet(file)
    Assert.All(again.Devices,fun d -> Assert.False d.Running)
    Assert.Equal("COM1",again.Devices[3].Get "Port")
}

open MyDebugTools.Host

[<Fact>]
let ``三台同协议设备独立上报，切换协议插件只关闭受影响的设备`` () = task {
    use host = new Host()
    let mutable workspace = None
    host.Add { Id="devices"; Title="模拟设备"; Core=false; Create=fun () -> Plugin() }
    host.Enable("devices",fun reg -> workspace <- Some(DeviceWorkspace.register reg (path())))
    let page = workspace.Value
    host.Add {Id="temperature"; Title="温度"; Core=false; Create=fun () -> Temperature.Plugin()}
    host.Enable "temperature"
    use sink = new UdpClient(local 0)
    let meters = [|
        for n in [20;30;40] do
            let d = page.Add $"温度计 {n}"
            d.Set("UdpPort",string(freePort()))
            d.Set("Target","127.0.0.1")
            d.Set("TargetPort",string(portOf sink))
            d.Set("Protocol","example.temperature.celsius")
            d.Set("Settings:example.temperature.celsius",$"1:{n}")
            d.Open()
            yield d |]
    let other = page.Add "无关"
    other.Set("UdpPort",string(freePort()))
    other.Open()
    Assert.Equal(3,(host.AffectedDevices "temperature").Length)
    let values = ResizeArray<string>()
    for _ in 1..3 do
        let! packet = receive sink
        values.Add(Text.Encoding.ASCII.GetString packet.Buffer)
    Assert.Equal<string>([|"20";"30";"40"|],values |> Seq.sort)
    do! host.StopDevices "temperature"
    host.Disable "temperature"
    Assert.All(meters,fun d -> Assert.False d.Running)
    Assert.True other.Running
    Assert.Throws<InvalidOperationException>(fun () -> meters[0].Open()) |> ignore
    host.Enable "temperature"
    Assert.False meters[0].Running
    meters[0].Open()
    let! p = receive sink
    Assert.Equal("20",Text.Encoding.ASCII.GetString p.Buffer)
    do! host.StopDevices "devices"
}

[<Fact>]
let ``TCP 测试协议按连接解析换行消息，未完成数据不进入下一条连接`` () = task {
    let create _ =
        let lines = Collections.Concurrent.ConcurrentDictionary<string,ResizeArray<byte>>()
        let mutable channel:DeviceChannel option = None
        let read (input:DeviceInput) : Task = task {
            let buffer = lines.GetOrAdd(input.Source.Key, fun _ -> ResizeArray())
            for b in input.Bytes do
                if b=10uy then
                    do! input.Reply(buffer.ToArray())
                    buffer.Clear()
                else buffer.Add b
        }
        { ProtocolInstance.create read with
            Start=fun c -> channel <- Some c
            ConnectionsChanged=fun () ->
                let connected = channel.Value.Peers()
                for k in lines.Keys do
                    if connected |> Array.forall (fun p -> p.Key<>k) then lines.TryRemove k |> ignore }
    let protocol = { Echo.definition with Create=create }
    use page = new Fleet(path(),fun () -> [|protocol|])
    let d = page.Add "TCP"
    let port = tcpPort()
    d.Set("Mode","TCP Server")
    d.Set("ListenPort",string port)
    d.Set("Protocol",protocol.Id)
    d.Open()
    use a = new TcpClient()
    do! a.ConnectAsync(IPAddress.Loopback,port)
    let stream = a.GetStream()
    do! stream.WriteAsync([|65uy|])
    wait (fun () -> d.Received>0L)
    do! stream.WriteAsync([|10uy;66uy;10uy;67uy|])
    let answer = Array.zeroCreate<byte> 2
    do! stream.ReadExactlyAsync(answer.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds 3.)
    Assert.Equal<byte>([|65uy;66uy|],answer)
    a.Close()
    wait (fun () -> d.Peers.Length=0)
    use b = new TcpClient()
    do! b.ConnectAsync(IPAddress.Loopback,port)
    do! b.GetStream().WriteAsync([|68uy;10uy|])
    b.ReceiveTimeout <- 3000
    Assert.Equal(68,b.GetStream().ReadByte())
    do! d.Close()
}

[<Fact>]
let ``无默认目标拒绝主动发送，单台日志满后滚动淘汰`` () = task {
    let ready = TaskCompletionSource<DeviceChannel>()
    let create _ =
        { ProtocolInstance.create (fun input -> input.Reply input.Bytes) with
            Start=fun channel -> ready.SetResult channel }
    let p = { Echo.definition with Create=create }
    use page = new Fleet(path(),fun () -> [|p|])
    let d = page.Add "数据源"
    let port = freePort()
    d.Set("UdpPort",string port)
    d.Set("Protocol",p.Id)
    d.Open()
    let! channel = ready.Task.WaitAsync(TimeSpan.FromSeconds 2.)
    Assert.Empty(channel.Peers())
    let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> channel.Send "other" [|0uy|])
    use peer = new UdpClient(local 0)
    for n in 1..1001 do
        let data = BitConverter.GetBytes(n)
        peer.Send(data,local port) |> ignore
        let! echoed = receive peer
        Assert.Equal<byte>(data,echoed.Buffer)
    do! d.Close()
    Assert.Equal(2000,d.Logs.Length)
    Assert.Equal(3,snd d.LogVersion)
    Assert.Equal<byte>(BitConverter.GetBytes(2),d.Logs[0].Bytes)
}
