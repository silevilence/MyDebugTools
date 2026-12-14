module MeterTests

open System
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open MyDebugTools.Contracts
open MyDebugTools.Devices
open MyDebugTools.Devices.Meter
open DeviceTests
open Xunit

let readEnergy = "6801000000000068110433333333B216"
let energy = "6801000000000068910833333333AB8967451616"
let writeEnergy = "68010000000000681410333333333333333333333333AB8967453916"
let ack = "680100000000006894006516"
let queryAddress = "68AAAAAAAAAAAA681300DF16"
let address = "680100000000006893063433333333339D16"
let settings json = {Read=fun () -> json
                     Save=ignore
                     Running=fun () -> false}
let setup (d:Device) (options:MeterOptions) =
    let file = {Version=1;Options=options;Rows=[||];Watch="";Field=0;Seconds=60}
    d.Set("Protocol",ElectricMeter.id)
    d.Set("Settings:"+ElectricMeter.id,Text.Json.JsonSerializer.Serialize file)

[<Fact>]
let ``常用标识自动命名，混合字段独立字节序，写入原子更新，监控字段独立`` () =
    let meter = Meter(settings "")
    for preset in Values.catalog do Values.normalize preset |> ignore
    Assert.Equal("当前组合有功总电能",(Values.standard "00000000").Value.Name)
    let r = {Id="aabbccdd";Name="多值";Types=[|"BCD2.1";"Int16";"Float32";"SBCD3.4";"Hex2"|]
             Values=[|"220.1";"-2";"1.5";"-12.3456";"ABCD"|]}
    meter.Set r
    let id = "AABBCCDD"
    let read () = meter.Context.ReadValue id |> Option.get |> Convert.ToHexString
    Assert.Equal("0122FEFF0000C03F563492ABCD",read())
    meter.Configure {meter.Options with LittleEndian=false;Address="123"}
    Assert.Equal("000000000123",meter.Options.Address)
    Assert.Equal("2201FFFE3FC00000923456ABCD",read())
    meter.Watch(id,1)
    let write (hex:string) = meter.Context.WriteValue id (Convert.FromHexString hex)
    Assert.True(write "220200043FC00000923456ABCD" |> Result.isOk)
    Assert.True(write "220300053FC00000923A56ABCD" |> Result.isError)
    Assert.True(write "2203" |> Result.isError)
    Assert.Equal("220200043FC00000923456ABCD",read())
    let item,index,samples = meter.Trace().Value
    Assert.Equal("220.2",item.Values[0])
    Assert.Equal(1,index)
    Assert.Equal<float>([|-2.;4.;4.|],Array.map snd samples)
    Assert.True(meter.Context.WriteValue "12345678" [|0xFFuy;1uy|] |> Result.isOk)
    Assert.Equal("FF01",(meter.Find "12345678").Value.Values[0])

[<Fact>]
let ``标识表导入导出不包含电表参数，损坏或重复标识不覆盖原值`` () =
    let meter = Meter(settings "")
    meter.Set {Id="02010100";Name="";Types=[|"BCD2.1"|];Values=[|"220.1"|]}
    let json = meter.Export()
    Assert.DoesNotContain("Password",json)
    let clone = Meter(settings "")
    clone.Import json
    Assert.Equal<Reading>(meter.Rows,clone.Rows)
    let bad = {meter.Rows[0] with Values=[|"220.11"|]}
    for items in [|[|meter.Rows[0];bad|];[|meter.Rows[0];meter.Rows[0]|]|] do
        let file = Text.Json.JsonSerializer.Serialize {Version=1;Rows=items}
        Assert.Throws<InvalidOperationException>(fun () -> clone.Import file) |> ignore
        Assert.Equal(json,clone.Export())

[<Fact>]
let ``回环电表地址、读写、异常、错误帧、密码及设备重启`` () = task {
    let file = path()
    use fleet = new Fleet(file)
    let d = fleet.Add "645"
    setup d {MeterConfig.defaults with AllowFE=false;RequirePassword=true;Password="02123456";LittleEndian=false}
    let port = freePort()
    d.Set("UdpPort",string port)
    d.Open()
    use client = new UdpClient(local 0)
    let exchange = ModbusTests.exchange client port
    do! exchange queryAddress address
    for frame in ["FE"+readEnergy;"6802000000000068110433333333B316";readEnergy.Replace("B216","0016")] do
        client.Send(Convert.FromHexString frame,local port) |> ignore
    do! exchange readEnergy "6801000000000068D10135D816"
    do! exchange writeEnergy "6801000000000068D40137DD16"
    do! exchange "68010000000000681410333333333545678933333333456789ABD716" ack
    do! exchange "680100000000006814103333333335456789333333332D8967455916" "6801000000000068D40134DA16"
    do! d.Close()
    use again = new Fleet(file)
    let restored = again.Devices[0]
    let value = (MeterConfig.load (restored.Get "Settings:devices.meter")).Rows[0]
    Assert.Equal("123456.78",value.Values[0])
    restored.Open()
    do! exchange readEnergy "6801000000000068910833333333456789AB1616"
}

[<Fact>]
let ``自定义表号与非零标识按低字节在前传输，复合字段按顺序写入`` () = task {
    use fleet = new Fleet(path())
    let d = fleet.Add "复合读数"
    let port = freePort()
    d.Set("UdpPort",string port)
    let row = {Id="AABBCCDD";Name="电压与偏差";Types=[|"BCD2.1";"Int16"|];Values=[|"0";"0"|]}
    let options = {MeterConfig.defaults with Address="129078563412"}
    let file = {Version=1;Options=options;Rows=[|row|];Watch=row.Id;Field=1;Seconds=30}
    d.Set("Protocol",ElectricMeter.id)
    d.Set("Settings:"+ElectricMeter.id,Text.Json.JsonSerializer.Serialize file)
    d.Open()
    use client = new UdpClient(local 0)
    let exchange = ModbusTests.exchange client port
    do! exchange queryAddress "68123456789012689306456789ABC3450716"
    do! exchange "6812345678901268141010FFEEDD3435363738393A3B345531322C16" "681234567890126894001A16"
    do! exchange "6812345678901268110410FFEEDD7516" "6812345678901268910810FFEEDD34553132E516"
    do! d.Close()
    let restored = Meter(settings (d.Get ("Settings:"+ElectricMeter.id)))
    let item,index,_ = restored.Trace().Value
    Assert.Equal(1,index)
    Assert.Equal(30,restored.Seconds)
    Assert.Equal<string>([|"220.1";"-2"|],item.Values)
}

[<Fact>]
let ``TCP 分连接保留半帧，连续命令仅回复一次，断开后清理`` () = task {
    use fleet = new Fleet(path())
    let d = fleet.Add "TCP 电表"
    let port = tcpPort()
    d.Set("Mode","TCP Server")
    d.Set("ListenPort",string port)
    d.Set("Protocol",ElectricMeter.id)
    d.Open()
    use a = new TcpClient()
    use b = new TcpClient()
    do! a.ConnectAsync(IPAddress.Loopback,port)
    do! b.ConnectAsync(IPAddress.Loopback,port)
    let send (c:TcpClient) (hex:string) =
        let bytes = Convert.FromHexString hex
        c.GetStream().Write(bytes,0,bytes.Length)
    let expect (c:TcpClient) (hex:string) = task {
        let data = Array.zeroCreate<byte> (hex.Length/2)
        do! c.GetStream().ReadExactlyAsync(data.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds 3.)
        Assert.Equal(hex,Convert.ToHexString data)
    }
    send a "FEFE"
    send a ("FEFE"+writeEnergy[..17])
    send b queryAddress
    do! expect b address
    send a (writeEnergy[18..]+readEnergy)
    do! expect a (ack+energy)
    send b readEnergy
    do! expect b energy
    wait (fun () -> d.Sent=4L)
    do! d.Close()
}

[<Fact>]
let ``外部协议与内置 645 共用一只电表，停用和版本不符不影响其他表`` () = task {
    use host = new MyDebugTools.Host.Host()
    let p = Builtins.protocols |> Array.find (fun p -> p.Id=ElectricMeter.id)
    host.Add {Id=p.Id;Title=p.Title;Core=false;Create=fun () -> Builtins.plugin p}
    host.Add {Id="devices";Title="模拟设备";Core=false;Create=fun () -> Plugin()}
    let mutable workspace = None
    host.Enable("devices",fun reg -> workspace <- Some(DeviceWorkspace.register reg (path())))
    host.Enable p.Id
    host.Add {Id="reader";Title="外部电表";Core=false;Create=fun () -> MeterReader.Plugin()}
    host.Enable "reader"
    host.Add {Id="future";Title="新版";Core=false;Create=fun () ->
        {new IDesktopPlugin with
            member _.Activate reg =
                (reg :?> IMeterProtocolRegistry).Register {Dlt645.definition with Id="future";MinVersion=2;MaxVersion=2}}}
    host.Enable "future"
    Assert.Contains("要求版本 2，实际版本 1",Assert.Single(host.Mismatches "future"))
    let fleet = workspace.Value
    let a,b = fleet.Add "共用",fleet.Add "普通表"
    let port = freePort()
    a.Set("UdpPort",string port)
    setup a {MeterConfig.defaults with Enabled=[|Dlt645.definition.Id;"example.energy"|]}
    a.Open()
    b.Set("UdpPort",string(freePort()))
    b.Set("Protocol",ElectricMeter.id)
    b.Open()
    use client = new UdpClient(local 0)
    let exchange = ModbusTests.exchange client port
    do! exchange writeEnergy ack
    do! exchange "3F" "78563412"
    Assert.Single(host.AffectedDevices "reader") |> ignore
    Assert.Equal(2,(host.AffectedDevices p.Id).Length)
    do! host.StopDevices "reader"
    host.Disable "reader"
    Assert.True b.Running
    Assert.False a.Running
    a.Open()
    do! exchange readEnergy energy
    do! a.Close()
    host.Enable "reader"
    a.Open()
    do! exchange "3F" "78563412"
    Assert.False(client.Client.Poll(50000,SelectMode.SelectRead))
    do! host.StopDevices "devices"
}

[<Fact>]
let ``串口空闲分帧处理前导字节及读表号`` () = task {
    match Environment.GetEnvironmentVariable "DEVICE_SERIAL_PAIR" with
    | null -> ()
    | pair ->
        let ports = pair.Split(',')
        use fleet = new Fleet(path())
        let d = fleet.Add "串口电表"
        d.Set("Mode","串口")
        d.Set("Port",ports[0])
        d.Set("Protocol",ElectricMeter.id)
        use peer = new IO.Ports.SerialPort(ports[1],9600,ReadTimeout=3000)
        peer.Open()
        d.Open()
        let bytes = Convert.FromHexString ("FEFEFEFE"+queryAddress)
        peer.Write(bytes,0,bytes.Length)
        let result = Array.init 18 (fun _ -> byte (peer.ReadByte()))
        Assert.Equal(address,Convert.ToHexString result)
        do! d.Close()
}
