module ModbusTests

open System
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open Xunit
open MyDebugTools.Devices
open DeviceTests
open MyDebugTools.Devices.Modbus

// Both suites use the same virtual serial pair.
[<assembly: CollectionBehavior(DisableTestParallelization=true)>]
do ()

let exchange (socket:UdpClient) port (request:string) (expected:string) = task {
    socket.Send(Convert.FromHexString request,local port) |> ignore
    let! reply = receive socket
    Assert.Equal(expected,Convert.ToHexString reply.Buffer)
}

[<Fact>]
let ``Modbus 单写后读回，设备间独立，重启保留`` () = task {
    let file = path()
    use fleet = new Fleet(file)
    let p = fleet.Protocols |> Array.find (fun p -> p.Title="Modbus")
    let d = fleet.Add "仪表"
    let port = freePort()
    d.Set("UdpPort",string port)
    d.Set("Protocol",p.Id)
    let b = fleet.Copy d
    d.Open()
    use client = new UdpClient(local 0)
    let check = exchange client port
    do! check "002A00000006010600000019" "002A00000006010600000019"
    do! check "002B00000006010300000001" "002B000000050103020019"
    do! d.Close()
    b.Open()
    do! check "002C00000006010300000001" "002C000000050103020000"
    do! b.Close()
    use again = new Fleet(file)
    again.Devices[0].Open()
    do! check "002D00000006010300000001" "002D000000050103020019"
}

[<Fact>]
let ``批量校验原子性，位顺序与地址越界异常`` () = task {
    use page = new Fleet(path())
    let d = page.Add "批量"
    let port = freePort()
    d.Set("Protocol",ModbusProtocol.definition.Id)
    d.Set("UdpPort",string port)
    d.Open()
    use client = new UdpClient(local 0)
    let check = exchange client port
    do! check "00010000000B01100002000204000A0102" "000100000006011000020002"
    do! check "00020000000901100002000202FFFF" "000200000003019003"
    do! check "000300000006010300020002" "000300000007010304000A0102"
    do! check "0004000000060104FFFF0002" "000400000003018402"
    do! check "000500000009010F0000000A028501" "000500000006010F0000000A"
    do! check "00060000000601050001FF00" "00060000000601050001FF00"
    do! check "00070000000601010000000A" "0007000000050101028701"
    do! check "00080000000601020000000A" "0008000000050102020000"
    do! check "000900000002017F" "00090000000301FF01"
    client.Send(Convert.FromHexString "000A000000060206000200FF",local port) |> ignore
    Assert.False(client.Client.Poll(100000,SelectMode.SelectRead))
    do! check "000B00000006010300020001" "000B00000005010302000A"
}

[<Fact>]
let ``TCP 两条连接的半包粘包各自解析，事务号原样返回`` () = task {
    use page = new Fleet(path())
    let d = page.Add "TCP 模拟"
    let port = tcpPort()
    d.Set("Protocol",ModbusProtocol.definition.Id)
    d.Set("Mode","TCP Server")
    d.Set("ListenPort",string port)
    d.Open()
    use a = new TcpClient()
    use b = new TcpClient()
    do! a.ConnectAsync(IPAddress.Loopback,port)
    do! b.ConnectAsync(IPAddress.Loopback,port)
    let send (client:TcpClient) (hex:string) = client.GetStream().WriteAsync(ReadOnlyMemory<byte>(Convert.FromHexString hex)).AsTask()
    let expect (client:TcpClient) (hex:string) = task {
        let bytes = Array.zeroCreate<byte> (hex.Length/2)
        do! client.GetStream().ReadExactlyAsync(bytes.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds 3.)
        Assert.Equal(hex,Convert.ToHexString bytes)
    }
    do! send a "12340000000601"
    wait (fun () -> d.Received>0L)
    do! send b "77770000000601060007FFFF"
    do! expect b "77770000000601060007FFFF"
    do! send a "0300070001ABCD00000006010400070001"
    do! expect a "123400000005010302FFFFABCD000000050104020000"
    do! d.Close()
}

[<Fact>]
let ``切换数据区和地址仍可回看同一寄存器的历史，重启只保留值`` () =
    let mutable json = ""
    let create () = Registers({Read=fun () -> json
                               Save=fun s -> json <- s
                               Running=fun () -> false})
    let values = create()
    values.Write(3,7,[|25|])
    values.Write(4,7,[|99|])
    values.Write(3,7,[|30|])
    values.Select(3,7)
    values.Watch()
    let trace = values.Trace() |> Array.map snd
    Assert.Equal<float>([|0.;25.;30.;30.|],trace)
    let restored = create()
    Assert.Equal<float>([|30.;30.|],restored.Trace() |> Array.map snd)
    Assert.Equal<int>([|99|],restored.Read(4,7,1))

[<Fact>]
let ``导入后保留非默认站号、曲线设置和四区末地址，外部读写互不串区`` () = task {
    use page = new Fleet(path())
    let d = page.Add "四区"
    let port = freePort()
    d.Set("Protocol",ModbusProtocol.definition.Id)
    d.Set("UdpPort",string port)
    let settingsKey = "Settings:" + ModbusProtocol.definition.Id
    let edit (device:Device) =
        Registers({ Read=fun () -> device.Get settingsKey
                    Save=fun json -> device.Set(settingsKey,json)
                    Running=fun () -> device.Running })
    let bank = edit d
    bank.SetStation 7
    bank.Define({Area=4;Address=65535;Format=2;Order=0},"末地址",1,"")
    bank.SetSeconds 300
    bank.Write(1,65535,[|1|])
    bank.Write(2,65535,[|1|])
    bank.Write(3,65535,[|65535|])
    bank.Write(4,65535,[|32768|])
    page.Export [|d|] |> page.Preview |> page.Import
    let imported = page.Devices[1]
    let restored = edit imported
    Assert.Equal(7,restored.Station)
    Assert.Equal<Target>(bank.Editing,restored.Editing)
    Assert.Equal("末地址",restored.Name restored.Editing)
    Assert.Equal(300,restored.Seconds)
    Assert.False(imported.Running)
    imported.Open()
    use client = new UdpClient(local 0)
    let check = exchange client port
    do! check "0011000000060701FFFF0001" "00110000000407010101"
    do! check "0012000000060705FFFF0000" "0012000000060705FFFF0000"
    do! check "0013000000060702FFFF0001" "00130000000407020101"
    do! check "0014000000060703FFFF0001" "001400000005070302FFFF"
    do! check "0015000000060704FFFF0001" "0015000000050704028000"
    do! imported.Close()
}

[<Fact>]
let ``串口 RTU 校验与广播写入`` () = task {
    match Environment.GetEnvironmentVariable "DEVICE_SERIAL_PAIR" with
    | null -> ()
    | pair ->
        let ports = pair.Split(',')
        use fleet = new Fleet(path())
        let d = fleet.Add "RTU"
        d.Set("Mode","串口")
        d.Set("Port",ports[0])
        d.Set("Protocol",ModbusProtocol.definition.Id)
        use peer = new IO.Ports.SerialPort(ports[1],9600,ReadTimeout=2000)
        peer.Open()
        d.Open()
        let send (hex:string) =
            let bytes = Convert.FromHexString hex
            peer.Write(bytes,0,bytes.Length)
        send "0106000000010000"
        wait (fun () -> d.Received=1L)
        send "00060000000149DB"
        wait (fun () -> d.Received=2L)
        Assert.Equal(0,peer.BytesToRead)
        send "010300000001840A"
        let response = Array.init 7 (fun _ -> byte (peer.ReadByte()))
        Assert.Equal("01030200017984",Convert.ToHexString response)
        do! d.Close()
}

[<Fact>]
let ``32 位格式覆盖四种字节排列、符号和浮点边界`` () =
    let target = {Area=3;Address=1;Format=6;Order=0}
    for i,raw in [0,[|0x1234;0x5678|];1,[|0x5678;0x1234|];2,[|0x3412;0x7856|];3,[|0x7856;0x3412|]] do
        let t = {target with Order=i}
        Assert.Equal<int>(raw,RegisterValue.parse t "12345678")
        Assert.Equal("12345678",RegisterValue.decode t raw 0 |> RegisterValue.display t)
    for fmt,text in [3,"4294967295";4,"-2147483648";5,"-12.375";1,"-32768";2,"FFFF"] do
        let t = {target with Format=fmt}
        let words = RegisterValue.parse t text
        Assert.Equal(text,RegisterValue.decode t words 0 |> RegisterValue.display t)
    for fmt,text in [3,"-1";3,"4294967296";4,"2147483648";5,"NaN";5,"1e99";6,"FFFFFFFFF"] do
        Assert.Throws<InvalidOperationException>(fun () ->
            RegisterValue.parse {target with Format=fmt} text |> ignore) |> ignore

[<Fact>]
let ``编辑与监控独立迁移，两字写入合并为单次变化，末地址禁止越界`` () =
    let mutable json = """{"Version":1,"Station":1,"Area":3,"Address":7,"Format":1,"Seconds":60,"Values":{}}"""
    let create () = Registers({Read=fun () -> json
                               Save=fun s -> json <- s
                               Running=fun () -> false})
    let bank = create()
    Assert.Equal<Target>(bank.Editing,bank.Monitor)
    let t = {Area=4;Address=65534;Format=3;Order=1}
    bank.Define(t,"总量",1,"")
    Assert.Equal(7,bank.Monitor.Address)
    bank.Watch()
    bank.Select(1,65535)
    bank.Write(4,65534,[|1;2|])
    bank.Write(4,65535,[|3|])
    bank.Write(1,65535,[|1|])
    Assert.Equal<float>([|0.;131073.;196609.;196609.|],bank.Trace() |> Array.map snd)
    Assert.Throws<InvalidOperationException>(fun () -> bank.Define({t with Address=65535},"",1,"")) |> ignore
    let restored = create()
    Assert.Equal<Target>(t,restored.Monitor)
    Assert.Equal<Target>(bank.Editing,restored.Editing)
    Assert.Equal<float>([|196609.;196609.|],restored.Trace() |> Array.map snd)

[<Fact>]
let ``混合定义按区独立，批量修改原子性和监控跟随`` () =
    let mutable json = ""
    let bank = Registers({Read=fun () -> json
                          Save=fun s -> json <- s
                          Running=fun () -> false})
    let t = {Area=3;Address=1;Format=5;Order=1}
    bank.Define(t,"温度",2,"-3.5")
    Assert.Equal("温度 2",bank.Name(bank.Resolve(3,4)))
    Assert.Equal(0,bank.Resolve(4,1).Format)
    bank.Select(3,2)
    Assert.Equal<Target>(t,bank.Editing)
    bank.Watch()
    let before = json
    Assert.Throws<InvalidOperationException>(fun () ->
        bank.Define({t with Address=0;Format=1},"冲突",3,"22")) |> ignore
    Assert.Equal(before,json)
    Assert.Throws<InvalidOperationException>(fun () ->
        bank.Define({t with Address=0},"占用",1,"12")) |> ignore
    Assert.Equal(-3.5,bank.Trace() |> Array.last |> snd)
    let raw = bank.Read(3,1,4)
    bank.Define({t with Format=3},"",2,"")
    Assert.Equal<int>(raw,bank.Read(3,1,4))
    Assert.Equal("温度 1",bank.Name bank.Monitor)
    Assert.Equal(3,bank.Monitor.Format)
    bank.ResetDefinition()
    Assert.Equal(0,bank.Monitor.Format)
    Assert.Equal(2,bank.Resolve(3,2).Address)
    Assert.Equal(3,bank.Resolve(3,3).Format)
    Assert.Equal<int>(raw,bank.Read(3,1,4))

[<Fact>]
let ``内置协议独立启停，旧设备所有者迁移，停用不影响其他协议`` () = task {
    use host = new MyDebugTools.Host.Host()
    let file = path()
    let writeLegacy () =
        use old = new Fleet(file)
        for p in Builtins.protocols do
            let d = old.Add p.Title
            d.Set("Protocol",p.Id)
            d.Set("Owner:"+p.Id,"devices")
            d.Set("UdpPort",string(freePort()))
    writeLegacy()
    for p in Builtins.protocols do
        host.Add {Id=p.Id;Title=p.Title;Core=false;Create=fun () -> Builtins.plugin p}
        host.Enable p.Id
    host.Add {Id="devices";Title="模拟设备";Core=false;Create=fun () -> Plugin()}
    let mutable workspace = None
    host.Enable("devices",fun reg -> workspace <- Some(DeviceWorkspace.register reg file))
    let page = workspace.Value
    let echo,modbus = page.Devices[0],page.Devices[1]
    echo.Open()
    modbus.Open()
    Assert.Single(host.AffectedDevices "devices.modbus") |> ignore
    Assert.Throws<InvalidOperationException>(fun () -> host.Disable "devices.modbus") |> ignore
    do! host.StopDevices "devices.modbus"
    host.Disable "devices.modbus"
    Assert.True echo.Running
    Assert.False modbus.Running
    Assert.Throws<InvalidOperationException>(fun () -> modbus.Open()) |> ignore
    host.Enable "devices.modbus"
    Assert.False modbus.Running
    modbus.Open()
    do! host.StopDevices "devices.echo"
    host.Disable "devices.echo"
    Assert.True modbus.Running
    Assert.Equal<string>([|ElectricMeter.id;ModbusProtocol.definition.Id|],page.Protocols |> Array.map _.Id |> Array.sort)
    do! host.StopDevices "devices"
}

let private tableBank () =
    Registers({Read=fun () -> ""
               Save=ignore
               Running=fun () -> false})

[<Fact>]
let ``表格筛选按逻辑行去重，远端更新后非零结果变化`` () =
    let bank = tableBank()
    let pair = { Area=3;Address=3;Format=5;Order=1 }
    bank.Define(pair,"Temp",1,"22.5")
    bank.Define({pair with Address=65535;Format=0;Order=0},"末项",1,"")
    bank.Write(3,6,[|41|])
    Assert.Equal(65535,bank.Query(3,0,"").Length)
    Assert.Equal<int>([|3;65535|],bank.Query(3,1,""))
    Assert.Equal<int>([|3;6|],bank.Query(3,2,""))
    Assert.Equal<int>([|3|],bank.Query(3,0,"tem"))
    bank.Write(3,3,[|0;0|])
    Assert.Equal<int>([|6|],bank.Query(3,2,""))
    Assert.Empty(bank.Query(4,1,""))

[<Fact>]
let ``表格混合格式复制到新位置，粘贴越界、错误和重叠不得部分写入`` () =
    let bank = tableBank()
    let row addr = bank.Resolve(3,addr)
    bank.Define({row 0 with Format=1},"误差",1,"-9")
    bank.Define({row 1 with Format=5;Order=1},"温度",1,"24.625")
    let copied = RegisterSheet.copy bank [|row 0;row 1|]
    RegisterSheet.paste bank [|row 7|] copied |> bank.Apply
    Assert.Equal("温度",bank.Name(row 8))
    Assert.Equal("24.625",bank.Reading(row 8))
    Assert.Equal<int>(bank.Read(3,0,3),bank.Read(3,7,3))
    let paste targets text = RegisterSheet.paste bank targets text |> bank.Apply
    paste [|row 0;row 7|] "-2\r\n-3"
    Assert.Equal("-2",bank.Reading(row 0))
    Assert.Equal("-3",bank.Reading(row 7))
    Assert.Throws<InvalidOperationException>(fun () -> paste [|row 0;row 7|] "123\n99999") |> ignore
    Assert.Throws<InvalidOperationException>(fun () -> paste [|row 65535|] "10\n20") |> ignore
    Assert.Throws<InvalidOperationException>(fun () -> paste [|row 5|] copied) |> ignore
    Assert.Equal("-2",bank.Reading(row 0))
    Assert.Equal("0",bank.Reading(row 5))
    Assert.Equal("0",bank.Reading(row 65535))

[<Fact>]
let ``旧版重叠的编辑和监控类型优先保留监控，重启保留图表布局`` () =
    let mutable json = """{"Version":1,"Station":1,"Area":3,"Address":0,"Format":5,"Order":1,
                   "Monitor":{"Area":3,"Address":1,"Format":0,"Order":0},"Seconds":60,"Values":{"131073":25}}"""
    let make () = Registers({Read=fun () -> json
                             Save=fun s -> json <- s
                             Running=fun () -> false})
    let bank = make()
    Assert.Equal(1,bank.Monitor.Address)
    Assert.Equal(0,bank.Monitor.Format)
    Assert.Equal(25.,bank.Trace() |> Array.last |> snd)
    bank.SaveChart(220.,true)
    Assert.Equal<float*bool>((220.,true),make().Chart)
