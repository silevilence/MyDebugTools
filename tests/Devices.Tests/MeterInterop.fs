module MeterInterop

open System
open System.Net
open System.Net.Sockets
open System.IO.Ports
open MyDebugTools.Devices
open MyDebugTools.Devices.Meter
open DeviceTests
open IecTests
open Xunit

// A second client: literal xDLMS vectors and independent frame checks.
// No Gurux or production frame/codec helpers are used here.
let bytes (s:string) = Convert.FromHexString s
let hex (b:byte[]) = Convert.ToHexString b
let wrapper (apdu:string) = bytes $"000100100001{apdu.Length/2:X4}{apdu}"
let crc (s:string) =
    let mutable r = 65535
    for b in bytes s do
        for bit in 0..7 do
            let odd = (r ^^^ (int b >>> bit)) &&& 1
            r <- (r >>> 1) ^^^ (odd*0x8408)
    $"{255-r%256:X2}{255-r/256:X2}"

let hdlc control (info:string) =
    let length = 7+(if info="" then 0 else 2+info.Length/2)
    let head = $"A{length:X3}0321{control:X2}"
    let body = if info="" then head else head+crc head+info
    bytes ("7E"+body+crc body+"7E")

let aarq = "601DA109060760857405080101BE10040E01000000065F1F0400621E5DFFFF"
let get = "C001C100030100010800FF0200"
let set = "C101C100030100010800FF020005000004D3"
let reset = "C301C100030100010800FF01010F00"
let list = "C001C1000F0000280000FF0200"
let release = "6203800100"
let writableMeter =
    withMethods (writable initial Cosem.energy) [|{Obis.standard 3 Cosem.energy 1 with Minimum=1}|]

let exercise link (exchange:byte[] -> byte[]) =
    let send control info =
        let raw = exchange (hdlc control info)
        let body = hex raw[1..raw.Length-4]
        Assert.Equal("7E"+body+crc body+"7E",hex raw)
        Assert.StartsWith("2103",body[4..])
        if raw.Length>9 then Assert.Equal(crc body[..9],body[10..13])
        raw
    let mutable sequence = 0
    let request apdu =
        if link then
            let n = sequence%8
            let reply = send (16+34*n) ("E6E600"+apdu)
            Assert.Equal(byte (16+n*2+((n+1)%8)*32),reply[5])
            Assert.Equal("E6E700",hex reply[8..10])
            sequence <- sequence+1
            hex reply[11..reply.Length-4]
        else
            let reply = exchange (wrapper apdu)
            Assert.Equal($"000100010010{reply.Length-8:X4}",hex reply[..7])
            hex reply[8..]
    let openLink () =
        if link then
            sequence <- 0
            Assert.Equal(0x73uy,(send 0x93 "8180080502020006020200")[5])
        Assert.StartsWith("61",request aarq)
    let close () =
        Assert.StartsWith("63",request release)
        if link then Assert.Equal(0x73uy,(send 0x53 "")[5])
    openLink()
    let objects = request list
    Assert.StartsWith("C401C1000103",objects)
    for ln in ["0000280000FF";"0000600100FF";"0100010800FF"] do Assert.Contains(ln,objects)
    Assert.Equal("C401C10002020F01161E",request "C001C100030100010800FF0300")
    Assert.Equal("C401C10005000004D2",request get)
    Assert.Equal("C501C100",request set)
    Assert.Equal("C401C10005000004D3",request get)
    Assert.Equal("C701C10000",request reset)
    Assert.Equal("C401C1000500000000",request get)
    close()
    openLink()
    Assert.Equal("C401C1000500000000",request get)
    close()

let stream link (write:byte[] -> unit) (read:int -> byte[]) data =
    write data
    let h = read (if link then 3 else 8)
    let n = if link then int (h[1] &&& 7uy)*256+int h[2]-1 else int h[6]*256+int h[7]
    Array.append h (read n)

[<Theory>]
[<InlineData(true,"TCP Server")>]
[<InlineData(false,"TCP Server")>]
[<InlineData(true,"TCP Client")>]
[<InlineData(false,"TCP Client")>]
[<InlineData(true,"UDP")>]
[<InlineData(false,"UDP")>]
[<InlineData(true,"串口")>]
[<InlineData(false,"串口")>]
let matrix link mode =
    use fleet = new Fleet(path())
    let d = fleet.Add mode
    configure d writableMeter
    d.Set("Mode",mode)
    let tcp (client:TcpClient) =
        client.ReceiveTimeout <- 3000
        let write (p:byte[]) =
            client.GetStream().Write(p,0,2)
            client.GetStream().Write(p,2,p.Length-2)
        exercise link (stream link write (receive client))
        Assert.False(client.Client.Poll(50000,SelectMode.SelectRead))
    match mode with
    | "UDP" ->
        let port = freePort()
        d.Set("UdpPort",string port)
        d.Open()
        use udp = new UdpClient(local 0)
        udp.Client.ReceiveTimeout <- 3000
        let exchange (p:byte[]) =
            udp.Send(p,local port) |> ignore
            let mutable remote = local 0
            let response = udp.Receive(&remote)
            Assert.Equal(port,remote.Port)
            response
        exercise link exchange
        Assert.False(udp.Client.Poll(50000,SelectMode.SelectRead))
    | "TCP Server" ->
        let port = tcpPort()
        d.Set("ListenPort",string port)
        d.Open()
        use client = connect port
        tcp client
    | "TCP Client" ->
        use listener = new TcpListener(local 0)
        listener.Start()
        d.Set("RemotePort",string (listener.LocalEndpoint :?> IPEndPoint).Port)
        d.Open()
        use client = listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds 3.).Result
        tcp client
    | _ ->
        match Environment.GetEnvironmentVariable "DEVICE_SERIAL_PAIR" with
        | null -> ()
        | pair ->
            let ports = pair.Split(',')
            d.Set("Port",ports[0])
            use peer = new SerialPort(ports[1],9600,ReadTimeout=3000)
            peer.Open()
            d.Open()
            let write (p:byte[]) = peer.Write(p,0,p.Length)
            exercise link (stream link write (fun n -> Array.init n (fun _ -> byte (peer.ReadByte()))))
            let both = Array.concat [bytes MeterTests.queryAddress;bytes MeterTests.queryAddress]
            write both
            Assert.Equal(MeterTests.address+MeterTests.address,hex (Array.init 36 (fun _ -> byte (peer.ReadByte()))))
            Assert.Equal(0,peer.BytesToRead)
    d.Close().GetAwaiter().GetResult()

[<Fact>]
let migration () =
    use profile = isolatedProfile()
    let path = path()
    let m = Counters.initialize {keyed 5 with Suite0=true}
    let op = {Obis.standard 3 second.Ln 1 with Minimum=3}
    let original = withMethods (writable custom second.Ln) [|op|]
    let iec = {original.Options.Iec with Masters=[|m|];Port=119;Address=23}
    let file = {original with Options={original.Options with Iec=iec}}
    use fleet = new Fleet(path)
    let d = fleet.Add "原表"
    configure d file
    let exported = fleet.Export [|d|]
    let clone = fleet.Copy d
    fleet.Import(fleet.Preview exported)
    use restored = new Fleet(path)
    for device in [clone;fleet.Devices[2];restored.Devices[1]] do
        let saved = MeterConfig.load (device.Get "Settings:devices.meter")
        Assert.False device.Running
        Assert.Equal<Reading>(file.Rows,saved.Rows)
        Assert.True((saved.Options.Iec={iec with Masters=[|Access.withoutSecrets m|]}))
        Assert.True(Access.missing saved.Options.Iec.Masters[0])
    Assert.DoesNotContain(m.BlockKey,exported)
    Assert.DoesNotContain(m.AuthKey,exported)
    let invalid = exported.Replace("BCD2.1","BadType")
    Assert.False((fleet.Preview invalid).[0].Valid)
    Assert.True((file=MeterConfig.load (d.Get "Settings:devices.meter")))

[<Fact>]
let expiryAndLegacy () =
    let legacy = """{"Version":1,"Options":{"Address":"1","LittleEndian":true,"AllowFE":true,"Password":"00000000","Enabled":["dlt645.2007"]},"Rows":[],"Seconds":60}"""
    let old = MeterConfig.load legacy
    Assert.Equal<string>([|"dlt645.2007"|],old.Options.Enabled)
    Assert.Equal(0L,old.Options.ClockEpoch)
    let mutable ticks = 0L
    let m = Meter(MeterTests.settings (Text.Json.JsonSerializer.Serialize initial))
    let a = Association(m,16,fun () -> ticks)
    let run p = (a.Handle (bytes p)).Value |> hex
    Assert.StartsWith("61",run aarq)
    Assert.Equal("C401C10005000004D2",run get)
    ticks <- 61000L
    Assert.Equal("D80101",run get)
    Assert.StartsWith("61",run aarq)
    Assert.Equal("C501C103",run set)
    Assert.Equal("C701C10300",run reset)
    Assert.Equal("C401C10005000004D2",run get)

[<Fact>]
let datagrams () =
    use fleet = new Fleet(path())
    let port = freePort()
    let d = fleet.Add "UDP"
    configure d (lls())
    d.Set("UdpPort",string port)
    d.Open()
    let peer () = new UdpClient(local 0)
    use a = peer()
    use b = peer()
    let send (udp:UdpClient) (data:byte[]) = udp.Send(data,local port) |> ignore
    let request (udp:UdpClient) p =
        send udp (wrapper p)
        let packet = udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds 3.).Result
        hex packet.Buffer[8..]
    let split = wrapper aarq
    send b split[..12]
    send b split[13..]
    Assert.Equal("D80101",request b get)
    Assert.StartsWith("61",request a (aarq[..aarq.Length-5]+"0040"))
    Assert.Equal("C401C10103",request a get)
    Assert.StartsWith("C402C10000000001",request a list)
    Assert.StartsWith("61",request b (aarq[..aarq.Length-5]+"0040"))
    Assert.StartsWith("C402C10000000001",request b list)
    Assert.Equal("C401C10113",request a "C002C100000002")
    Assert.StartsWith("63",request a release)
    Assert.StartsWith("C402C1",request b "C002C100000001")
    Assert.Equal("D80101",request a get)
    d.Close().GetAwaiter().GetResult()
    d.Open()
    Assert.Equal("D80101",request b get)

let dlt code (payload:string) =
    let data = bytes payload |> Array.map (fun b -> b+0x33uy)
    let frame = Array.append (bytes $"6801000000000068{code}{data.Length:X2}") data
    Array.append frame [|Array.fold (+) 0uy frame;0x16uy|]

[<Fact>]
let mixed () =
    use fleet = new Fleet(path())
    let file = writable initial "1.0.32.7.0.255"
    let file = {file with Rows=Array.append initial.Rows [|preset "02010100" "0"|]}
    let d,port = server fleet file
    use tcp = connect port
    let send (p:byte[]) = tcp.GetStream().Write p
    let link = hdlc 0x93 ""
    let broken = Array.copy link
    broken[6] <- 0uy
    send (Array.concat [broken;link;wrapper aarq])
    Assert.Equal(0x73uy,(hdlcReply tcp)[5])
    Assert.Equal(0x61uy,(wrapperReply tcp)[8])
    send (hdlc 0x10 ("E6E600"+aarq))
    Assert.Equal(0x61uy,(hdlcReply tcp)[11])
    let setVolts = hdlc 0x32 "E6E600C101C100030100200700FF02000500000899"
    send (Array.append setVolts setVolts)
    let result = hdlcReply tcp
    Assert.Equal("C501C100",hex result[11..14])
    Assert.Equal<byte>(result,hdlcReply tcp)
    send (dlt "11" "00010102")
    Assert.Equal<byte>(dlt "91" "000101020122",receive tcp 18)
    send (wrapper "C001C100030100200700FF0200")
    Assert.Equal("C401C1000500000899",hex ((wrapperReply tcp)[8..]))
    send (dlt "14" "00000100000000000000000035120000")
    Assert.Equal(MeterTests.ack,hex (receive tcp 12))
    send (Array.append (hdlc 0x54 ("E6E600"+get)) (wrapper get))
    Assert.Equal("C401C10005000004D3",hex ((hdlcReply tcp)[11..19]))
    Assert.Equal("C401C10005000004D3",hex ((wrapperReply tcp)[8..]))
    Assert.False(tcp.Client.Poll(50000,SelectMode.SelectRead))

[<Fact>]
let interleavedBlocksAndTimeout () =
    use fleet = new Fleet(path())
    let _,port = server fleet catalog
    use a = connect port
    use b = connect port
    let request (tcp:TcpClient) apdu =
        tcp.GetStream().Write(wrapper apdu)
        hex ((wrapperReply tcp)[8..])
    let login tcp size = Assert.StartsWith("61",request tcp (aarq[..aarq.Length-5]+size))
    login a "0040"
    login b "0060"
    let one = request a list
    let two = request b list
    Assert.NotEqual(one.Length,two.Length)
    Assert.StartsWith("C402C10000000002",request a "C002C100000001")
    a.Dispose()
    Assert.StartsWith("C402C10000000002",request b "C002C100000001")
    let partial = bytes "0001001000010800C0"
    b.GetStream().Write partial
    Threading.Thread.Sleep 3100
    Assert.Equal("C401C10005000004D2",request b get)
    let noise = bytes "000100100001FFFF"
    b.GetStream().Write noise
    Assert.Equal("C401C10005000004D2",request b get)

[<Fact>]
let reconnectAfterMigration () =
    use profile = isolatedProfile()
    let m = Counters.initialize {keyed 5 with Suite0=true}
    use fleet = new Fleet(path())
    let d = fleet.Add "迁移"
    configure d (securedFile m)
    fleet.Import(fleet.Preview (fleet.Export [|d|]))
    let imported = fleet.Devices[1]
    let file = MeterConfig.load (imported.Get "Settings:devices.meter")
    let meter = Meter(MeterTests.settings (Text.Json.JsonSerializer.Serialize file))
    let a = Association(meter,m.Client)
    Assert.True((a.Handle (bytes aarq)).IsNone)
    let fresh = Counters.initialize {keyed 5 with Suite0=true}
    let newFile = {file with Options={file.Options with Iec={file.Options.Iec with Masters=[|fresh|]}}}
    configure imported newFile
    let port = tcpPort()
    imported.Set("Mode","TCP Server")
    imported.Set("ListenPort",string port)
    imported.Open()
    use tcp = connect port
    let client = highClient Gurux.DLMS.Enums.InterfaceType.WRAPPER fresh
    let run = handshake tcp client
    let item = Gurux.DLMS.Objects.GXDLMSRegister(Cosem.energy)
    Assert.Equal(1234,unbox<int> (run (client.Read(item,2))).Value)
