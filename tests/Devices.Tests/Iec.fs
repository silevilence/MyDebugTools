module IecTests

open System
open System.Net
open System.Net.Sockets
open System.Text.Json
open Gurux.DLMS
open Gurux.DLMS.Enums
open Gurux.DLMS.Secure
open MyDebugTools.Devices
open MyDebugTools.Devices.Meter
open DeviceTests
open MeterTests
open Xunit

let preset key value = {(Values.standard key).Value with Values=[|value|]}
let initial =
    {MeterConfig.load "" with
        Options={MeterConfig.defaults with Enabled=[|"iec46";"iec47";"dlt645.2007"|]}
        Rows=[|preset "00000000" "99.99"; preset "00010000" "12.34"|]}

let configure (d:Device) file =
    d.Set("Protocol",ElectricMeter.id)
    d.Set("Settings:"+ElectricMeter.id,JsonSerializer.Serialize<MeterFile> file)

let server (fleet:Fleet) file =
    let d = fleet.Add "IEC"
    let port = tcpPort()
    d.Set("Mode","TCP Server")
    d.Set("ListenPort",string port)
    configure d file
    d.Open()
    d,port

let connect (port:int) =
    let tcp = new TcpClient(ReceiveTimeout=3000,NoDelay=true)
    tcp.Connect(IPAddress.Loopback,port)
    tcp

let receive (tcp:TcpClient) n =
    let bytes = Array.zeroCreate<byte> n
    tcp.GetStream().ReadExactly bytes
    bytes
let wrapperReply tcp =
    let h = receive tcp 8
    Array.append h (receive tcp (int h[6]*256+int h[7]))

let clientFor mode =
    let c = GXDLMSSecureClient()
    c.UseLogicalNameReferencing <- true
    c.ClientAddress <- 16
    c.ServerAddress <- 1
    c.InterfaceType <- mode
    c

let hdlcReply tcp =
    let h = receive tcp 3
    Assert.Equal(126uy,h[0])
    Array.append h (receive tcp (int (h[1] &&& 7uy)*256+int h[2]-1))

let exchange (tcp:TcpClient) (c:GXDLMSSecureClient) (packets:byte[][]) =
    let reply = GXReplyData()
    let send (p:byte[]) =
        tcp.GetStream().Write p
        let frame = if c.InterfaceType=InterfaceType.HDLC then hdlcReply tcp else wrapperReply tcp
        Assert.True(c.GetData(frame,reply,GXReplyData()),Convert.ToHexString frame)
    for p in packets do send p
    while reply.IsMoreData do send (c.ReceiverReady reply)
    Assert.Equal(0s,reply.Error)
    reply

let login tcp (c:GXDLMSSecureClient) =
    let run = exchange tcp c
    if c.InterfaceType=InterfaceType.HDLC then c.ParseUAResponse((run [|c.SNRMRequest()|]).Data)
    c.ParseAAREResponse((run (c.AARQRequest())).Data)
    run

[<Fact>]
let guruxWrapper () =
    use fleet = new Fleet(path())
    let d,port = server fleet initial
    use tcp = connect port
    let c = clientFor InterfaceType.WRAPPER
    let run = login tcp c
    let read (name:string) cls attr = (run (c.Read((let o = GXDLMSClient.CreateObject(cls) in o.LogicalName <- name; o),attr))).Value
    Assert.Equal("000000000001",string (read Cosem.serial ObjectType.Data 2))
    Assert.Equal(1234,unbox<int> (read Cosem.energy ObjectType.Register 2))
    let scale = read Cosem.energy ObjectType.Register 3 :?> Collections.IList
    Assert.Equal(1,Convert.ToInt32 scale[0])
    Assert.Equal(30,Convert.ToInt32 scale[1])
    use other = connect port
    let get = (c.Read(Objects.GXDLMSRegister(Cosem.energy),2))[0]
    other.GetStream().Write get
    Assert.Equal(0xD8uy,(wrapperReply other)[8])
    let wrong = Array.copy get
    wrong[5] <- 2uy
    tcp.GetStream().Write wrong
    tcp.GetStream().Write(get,0,3)
    let both = Array.append get[3..] get
    tcp.GetStream().Write both
    for _ in 1..2 do Assert.Equal(0xC4uy,(wrapperReply tcp)[8])
    run (c.ReleaseRequest()) |> ignore
    tcp.GetStream().Write get
    Assert.Equal(0xD8uy,(wrapperReply tcp)[8])
    wait (fun () -> d.Sent=9L)

[<Fact>]
let guruxHdlc () =
    use fleet = new Fleet(path())
    let _,port = server fleet initial
    use tcp = connect port
    let c = clientFor InterfaceType.HDLC
    c.HdlcSettings.MaxInfoRX <- 32us
    c.HdlcSettings.MaxInfoTX <- 32us
    let run = login tcp c
    let read () = (run (c.Read(Objects.GXDLMSRegister(Cosem.energy),2))).Value
    Assert.Equal(1234,unbox<int> (read()))
    let query = Convert.FromHexString queryAddress
    tcp.GetStream().Write query
    Assert.Equal(address,Convert.ToHexString(receive tcp 18))
    let other = clientFor InterfaceType.WRAPPER
    let wrapper = login tcp other
    Assert.Equal(1234,unbox<int> (wrapper (other.Read(Objects.GXDLMSRegister(Cosem.energy),2))).Value)
    Assert.Equal(1234,unbox<int> (read()))
    run (c.ReleaseRequest()) |> ignore
    run [|c.DisconnectRequest()|] |> ignore

let catalog =
    let select (r:Reading) =
        match r.Id with
        | "02010100" -> preset r.Id "220.1"
        | "02030000" -> preset r.Id "-12.3456"
        | "00010000" -> preset r.Id "12.34"
        | _ -> r
    {initial with Rows=Array.map select Values.catalog}

let discover (c:GXDLMSSecureClient) run =
    let reply:GXReplyData = run (c.GetObjectsRequest())
    c.ParseObjects(reply.Data,true)

[<Theory>]
[<InlineData(InterfaceType.WRAPPER)>]
[<InlineData(InterfaceType.HDLC)>]
let directory mode =
    use fleet = new Fleet(path())
    let d,port = server fleet catalog
    use tcp = connect port
    let c = clientFor mode
    c.MaxReceivePDUSize <- 96us
    let run = login tcp c
    let entries = discover c run
    Assert.True(d.Sent>10L)
    Assert.Equal(35,entries.Count)
    for m in Obis.common |> Array.filter (fun m -> m.Class<>8) do
        let item = entries.FindByLN(enum<ObjectType> m.Class,m.Ln)
        Assert.NotNull item
        Assert.Equal(0,int item.Version)
        if m.Class=3 then
            let expected = match m.Source with "02010100" -> 2201 | "02030000" -> -123456 | "00010000" -> 1234 | _ -> 0
            Assert.Equal(expected,unbox<int> (run (c.Read(item,2))).Value)

let multi = {Id="ABCDEF00";Name="复合";Types=[|"UInt8";"BCD2.1";"Hex2"|];Values=[|"7";"220.1";"ABCD"|]}
let second =
    {Class=3;Ln="1.0.99.2.0.255";Label="第二项";Source=multi.Id;Field=1;Kind="BCD2.1";Scale= -1;Unit=35}
let custom =
    let iec = {initial.Options.Iec with Mappings=[|second|]}
    {initial with Rows=[|multi|];Options={initial.Options with Iec=iec}}

[<Fact>]
let mappedField () =
    use fleet = new Fleet(path())
    let d,port = server fleet custom
    use tcp = connect port
    let c = clientFor InterfaceType.WRAPPER
    let run = login tcp c
    Assert.Equal(2201,unbox<int> (run (c.Read(Objects.GXDLMSRegister(second.Ln),2))).Value)
    let meter = Meter(settings (d.Get "Settings:devices.meter"))
    let read () = Cosem.read meter 1 3 second.Ln 2
    let expected = read()
    meter.Set {multi with Values=[|"8";"220.1";"ABCD"|]}
    Assert.True((expected=read()))
    meter.Remove multi.Id
    Assert.True(Result.isError (read()))
    meter.Set multi
    Assert.True((expected=read()))
    Assert.Throws<InvalidOperationException>(fun () -> Obis.validate [|second;second|]) |> ignore

let testSecret = Text.Encoding.ASCII.GetBytes "test-lls"
let lls () =
    let m = {Access.guest with Client=17;Auth=1;Secret=Access.protect testSecret}
    let iec = {initial.Options.Iec with Masters=[|Access.guest;m|];Rules=[|{Ln=Cosem.energy;Attribute=2;Read=2;Write=0}|]}
    {initial with Options={initial.Options with Iec=iec}}

[<Theory>]
[<InlineData(InterfaceType.WRAPPER)>]
[<InlineData(InterfaceType.HDLC)>]
let lowAuthentication mode =
    use fleet = new Fleet(path())
    let file = lls()
    let d,port = server fleet file
    let containsSecret (s:string) =
        Assert.DoesNotContain(file.Options.Iec.Masters[1].Secret,s)
        Assert.DoesNotContain("test-lls",s)
    containsSecret (fleet.Export [|d|])
    containsSecret ((fleet.Copy d).Get "Settings:devices.meter")
    use tcp = connect port
    let c = clientFor mode
    c.ClientAddress <- 17
    let reject () = Assert.ThrowsAny<GXDLMSException>(fun () -> login tcp c |> ignore) |> ignore
    reject()
    c.Authentication <- Authentication.Low
    c.Password <- [||]
    reject()
    c.Password <- [|1uy|]
    Assert.ThrowsAny<GXDLMSException>(fun () -> login tcp c |> ignore) |> ignore
    c.Password <- testSecret
    let run = login tcp c
    let item = Objects.GXDLMSRegister(Cosem.energy)
    Assert.Equal(1234,unbox<int> (run (c.Read(item,2))).Value)
    use guest = connect port
    let g = clientFor mode
    let entries = discover g (login guest g)
    Assert.Equal(AccessMode.NoAccess,entries.FindByLN(ObjectType.Register,Cosem.energy).GetAccess 2)

let writable (file:MeterFile) name =
    let rule = {Ln=name;Attribute=2;Read=1;Write=1}
    let iec = file.Options.Iec
    {file with Options={file.Options with Iec={iec with Rules=Array.append iec.Rules [|rule|]}}}

let setInt (c:GXDLMSSecureClient) name (value:int) =
    let item = Objects.GXDLMSRegister(name:string)
    item.SetDataType(2,DataType.Int32)
    item.Value <- value
    c.Write(item,2)

[<Fact>]
let crossProtocolWrite () =
    use fleet = new Fleet(path())
    let d,port = server fleet (writable custom second.Ln)
    use a = connect port
    use b = connect port
    let h,w = clientFor InterfaceType.HDLC,clientFor InterfaceType.WRAPPER
    let first,last = login a h,login b w
    let item = Objects.GXDLMSRegister(second.Ln)
    first (setInt h second.Ln 2212) |> ignore
    Assert.Equal(2212,unbox<int> (last (w.Read(item,2))).Value)
    last (setInt w second.Ln 2201) |> ignore
    Assert.Equal(2201,unbox<int> (first (h.Read(item,2))).Value)
    let meter = Meter(settings (d.Get "Settings:devices.meter"))
    meter.Watch(multi.Id,1)
    let write = Cosem.write meter 1 3 second.Ln 2
    Assert.Equal(12uy,write (Wire.hex "0500002710"))
    Assert.Equal(12uy,write (Wire.hex "0600000899"))
    Assert.Equal(0uy,write (Wire.hex "050000089A"))
    Assert.Equal(0uy,write (Wire.hex "050000089A"))
    let row,_,samples = meter.Trace().Value
    Assert.Equal<string>([|"7";"220.2";"ABCD"|],row.Values)
    Assert.Equal(3,samples.Length)

let withMethods (file:MeterFile) methods =
    {file with Options={file.Options with Iec={file.Options.Iec with Methods=methods}}}

[<Theory>]
[<InlineData(InterfaceType.WRAPPER)>]
[<InlineData(InterfaceType.HDLC)>]
let actions mode =
    let reset = {Obis.standard 3 second.Ln 1 with Minimum=1}
    let parameter = {reset with Number=2;Source=multi.Id;Kind="UInt8";Parameter="Int32";Label="赋值"}
    let fixedOp = {parameter with Number=3;Parameter="固定值";Constant="42"}
    use fleet = new Fleet(path())
    let d,port = server fleet (withMethods custom [|reset;parameter;fixedOp|])
    use tcp = connect port
    let c = clientFor mode
    let run = login tcp c
    let item = Objects.GXDLMSRegister(second.Ln)
    run (item.Reset c) |> ignore
    Assert.Equal(0,unbox<int> (run (c.Read(item,2))).Value)
    let check value =
        let file = MeterConfig.load (d.Get "Settings:devices.meter")
        Assert.Equal<string>([|value;"0.0";"ABCD"|],file.Rows[0].Values)
    run (c.Method(item,2,99,DataType.Int32)) |> ignore
    check "99"
    run (c.Method(item,3,0y,DataType.Int8)) |> ignore
    check "42"

let timed =
    let op = {Obis.standard 8 Obis.clock 6 with Minimum=1}
    let file = {initial with Rows=[|preset MeterClock.date "24022803";preset MeterClock.time "235958"|]}
    withMethods (writable file Obis.clock) [|op|]

[<Fact>]
let clockRollover () =
    let mutable now = 10000L
    let mutable json = JsonSerializer.Serialize timed
    let create () = Meter({settings "" with Read=(fun () -> json);Save=(fun s -> json<-s)},fun () -> now)
    let m = create()
    m.Configure {m.Options with ClockEpoch=1L}
    now <- now+3000L
    let leap = DateTime(2024,2,29,0,0,1)
    Assert.True((m.Clock=Ok leap))
    Assert.Equal("04290224",Convert.ToHexString((m.Context.ReadValue MeterClock.date).Value))
    let restored = create()
    Assert.True((restored.Clock=Ok leap))
    Assert.True(Result.isError (restored.Context.WriteValue MeterClock.date (Wire.hex "04300224")))
    restored.Configure {restored.Options with ClockEpoch=0L}
    now <- now+60000L
    Assert.True((restored.Clock=Ok leap))

[<Fact>]
let shiftTime () =
    use fleet = new Fleet(path())
    let d,port = server fleet timed
    use tcp = connect port
    let c = clientFor InterfaceType.WRAPPER
    let run = login tcp c
    let clock = Objects.GXDLMSClock()
    let read () = unbox<byte[]> (run (c.Read(clock,2))).Value
    let start = read()
    run (clock.ShiftTime(c,5)) |> ignore
    Assert.Equal<byte>((MeterClock.encode (DateTime(2024,2,29,0,0,3)))[2..],read())
    run (clock.ShiftTime(c,-5)) |> ignore
    Assert.Equal<byte>(start,read())
    clock.Time <- GXDateTime(DateTime(2024,12,31,23,59,58))
    run (c.Write(clock,2)) |> ignore
    Assert.Equal<byte>((MeterClock.encode (DateTime(2024,12,31,23,59,58)))[2..],read())
    let m = Meter(settings (d.Get "Settings:devices.meter"))
    let set = Cosem.write m 1 8 Obis.clock 2
    let dt = DateTime(2026,12,31,23,59,58)
    let bytes = MeterClock.encode dt
    Assert.Equal(0uy,set bytes)
    bytes[4] <- 13uy
    Assert.Equal(12uy,set bytes)
    Assert.True((m.Clock=Ok dt))
    Assert.Equal(0uy,Cosem.action m 1 8 Obis.clock 6 (Wire.hex "01100003"))
    Assert.True((m.Clock=Ok (dt.AddSeconds 3.)))

let password = Text.Encoding.ASCII.GetBytes "test-credentials"
let secureMaster auth =
    {Access.guest with Client=18;Auth=int auth;Secret=Access.protect password
                       Caller="4142434445464748";Responder="4D45544552303031"}

let highFile (m:Master) =
    let rule = {Ln=Cosem.energy;Attribute=2;Read=3;Write=0}
    let iec = {initial.Options.Iec with Masters=[|m|];Rules=[|rule|]}
    {initial with Options={initial.Options with Iec=iec}}

let highClient mode (m:Master) =
    let c = clientFor mode
    c.ClientAddress <- m.Client
    c.Authentication <- enum<Authentication> m.Auth
    c.Password <- password
    c.Ciphering.SystemTitle <- Convert.FromHexString m.Caller
    if m.Suite0 then c.Ciphering.Security <- Security.AuthenticationEncryption
    c.IncreaseInvocationCounterForGMacAuthentication <- true
    if Access.needsKeys m then
        c.Ciphering.BlockCipherKey <- (Access.unlock m.BlockKey).Value
        c.Ciphering.AuthenticationKey <- (Access.unlock m.AuthKey).Value
        c.Ciphering.InvocationCounter <- 1u
    c

let handshake tcp (c:GXDLMSSecureClient) =
    let run = login tcp c
    c.ParseApplicationAssociationResponse((run (c.GetApplicationAssociationRequest())).Data)
    run

[<Theory>]
[<InlineData(InterfaceType.WRAPPER,2)>]
[<InlineData(InterfaceType.WRAPPER,6)>]
[<InlineData(InterfaceType.HDLC,2)>]
[<InlineData(InterfaceType.HDLC,6)>]
let high mode auth =
    let m = secureMaster auth
    use fleet = new Fleet(path())
    let _,port = server fleet (highFile m)
    use tcp = connect port
    let c = highClient mode m
    let run = handshake tcp c
    let item = Objects.GXDLMSRegister(Cosem.energy)
    Assert.Equal(1234,unbox<int> (run (c.Read(item,2))).Value)
    run (c.ReleaseRequest()) |> ignore

[<Fact>]
let staleChallenge () =
    let m = secureMaster 6
    let meter = Meter(settings (JsonSerializer.Serialize (highFile m)))
    let mutable ticks = 0L
    let server = Association(meter,m.Client,fun () -> ticks)
    let c = highClient InterfaceType.WRAPPER m
    let associate () =
        let aarq = (c.AARQRequest())[0]
        let aare = (server.Handle aarq[8..]).Value
        c.ParseAAREResponse(GXByteBuffer aare)
        (c.GetApplicationAssociationRequest())[0] |> Array.skip 8
    let old = associate()
    let get = Wire.hex "C001C100030100010800FF0200"
    Assert.Equal(0xD8uy,(server.Handle get).Value[0])
    associate() |> ignore
    Assert.Equal(3uy,(server.Handle old).Value[3])
    Assert.Equal(0xD8uy,(server.Handle get).Value[0])
    let expired = associate()
    ticks <- 31000L
    Assert.Equal(3uy,(server.Handle expired).Value[3])
    let fresh = associate()
    Assert.Equal(0uy,(server.Handle fresh).Value[3])
    Assert.Equal(0xC4uy,(server.Handle get).Value[0])

// The assembly runs serially because its tests share machine ports.
let isolatedProfile () =
    let previous = Environment.GetEnvironmentVariable "LOCALAPPDATA"
    Environment.SetEnvironmentVariable("LOCALAPPDATA",IO.Path.GetDirectoryName(path()))
    {new IDisposable with
        member _.Dispose() = Environment.SetEnvironmentVariable("LOCALAPPDATA",previous)}

let keyed auth =
    let key () = System.Security.Cryptography.RandomNumberGenerator.GetBytes 16 |> Access.protect
    {secureMaster auth with BlockKey=key();AuthKey=key();Owner=Guid.NewGuid().ToString("N")} |> Counters.initialize

[<Theory>]
[<InlineData(InterfaceType.WRAPPER)>]
[<InlineData(InterfaceType.HDLC)>]
let gmac mode =
    use profile = isolatedProfile()
    let m = keyed 5
    use fleet = new Fleet(path())
    let _,port = server fleet (highFile m)
    use tcp = connect port
    let c = highClient mode m
    let run = handshake tcp c
    let item = Objects.GXDLMSRegister(Cosem.energy)
    Assert.Equal(1234,unbox<int> (run (c.Read(item,2))).Value)
    Assert.Equal(1L,Counters.current m true)
    Assert.Equal(1L,Counters.current m false)

[<Fact>]
let counterPersistence () =
    use profile = isolatedProfile()
    let m = keyed 5
    let challenge = Array.zeroCreate 16
    let proof n = Wire.tlv 9uy (Gcm.gmac m false n challenge)
    let bad = proof 999u
    bad[10] <- bad[10] ^^^ 1uy
    Assert.False(Gcm.verify m challenge bad)
    Assert.True(Gcm.verify m challenge (proof 3u))
    Assert.Throws<InvalidOperationException>(fun () -> Gcm.verify m challenge (proof 3u) |> ignore) |> ignore
    let restored = JsonSerializer.Deserialize<Master>(JsonSerializer.Serialize m)
    Assert.Equal(3L,Counters.current restored false)
    Assert.Throws<InvalidOperationException>(fun () -> Counters.initialize {m with Owner="another"} |> ignore) |> ignore
    let maxed = Counters.initialize {m with FirstSend=UInt32.MaxValue}
    Assert.Equal(UInt32.MaxValue,Counters.next maxed)
    Assert.Throws<InvalidOperationException>(fun () -> Counters.next m |> ignore) |> ignore

let securedFile m =
    let rule = {Ln=Cosem.energy;Attribute=2;Read=1;Write=2}
    let reset = {Obis.standard 3 Cosem.energy 1 with Minimum=3}
    let iec = {catalog.Options.Iec with Masters=[|m|];Rules=[|rule|];Methods=[|reset|]}
    {catalog with Options={catalog.Options with Iec=iec}}

[<Theory>]
[<InlineData(InterfaceType.WRAPPER,2)>]
[<InlineData(InterfaceType.WRAPPER,5)>]
[<InlineData(InterfaceType.WRAPPER,6)>]
[<InlineData(InterfaceType.HDLC,2)>]
[<InlineData(InterfaceType.HDLC,5)>]
[<InlineData(InterfaceType.HDLC,6)>]
let secureMatrix mode auth =
    use profile = isolatedProfile()
    for suite in [false;true] do
        let m = Counters.initialize {keyed auth with Suite0=suite}
        use fleet = new Fleet(path())
        let d,port = server fleet (securedFile m)
        let mutable counter = 1u
        for _ in 1..2 do
            use tcp = connect port
            let c = highClient mode m
            c.Ciphering.InvocationCounter <- counter
            c.MaxReceivePDUSize <- 256us
            let run = handshake tcp c
            let items = discover c run
            Assert.Equal(35,items.Count)
            let r = Objects.GXDLMSRegister(Cosem.energy)
            run (setInt c Cosem.energy 1235) |> ignore
            Assert.Equal(1235,unbox<int> (run (c.Read(r,2))).Value)
            run (r.Reset c) |> ignore
            Assert.Equal(0,unbox<int> (run (c.Read(r,2))).Value)
            run (c.ReleaseRequest()) |> ignore
            counter <- c.Ciphering.InvocationCounter
        if suite then
            Assert.True(Counters.current m true>20L)
            Assert.True(Counters.current m false>20L)
        if mode=InterfaceType.WRAPPER then
            let tags = d.Logs |> Array.choose (fun e -> if e.Bytes.Length>8 then Some e.Bytes[8] else None) |> Set.ofArray
            for tag in [0xC0uy;0xC1uy;0xC3uy;0xC4uy;0xC5uy;0xC7uy] do
                Assert.Equal(not suite,tags.Contains tag)
                Assert.Equal(suite,tags.Contains(tag+8uy))

[<Fact>]
let protectedClockReplay () =
    use profile = isolatedProfile()
    let m = Counters.initialize {keyed 6 with Suite0=true}
    let settings = {timed.Options.Iec with Masters=[|m|]}
    let file = {timed with Options={timed.Options with Iec=settings}}
    use fleet = new Fleet(path())
    let d,port = server fleet file
    use tcp = connect port
    let c = highClient InterfaceType.WRAPPER m
    let run = handshake tcp c
    let clock = Objects.GXDLMSClock()
    let move = clock.ShiftTime(c,3)
    let packet = move[0]
    let bad = Array.copy packet
    bad[11] <- 100uy
    let previous = Counters.current m false
    let send (p:byte[]) =
        tcp.GetStream().Write p
        Assert.False(tcp.Client.Poll(75000,SelectMode.SelectRead))
    send bad
    let plain = Wire.hex "0001001200010010C301C100080000010000FF0601100003"
    send plain
    Assert.Equal(previous,Counters.current m false)
    run move |> ignore
    send packet
    let read = (run (c.Read(clock,2))).Value :?> byte[]
    Assert.Equal<byte>((MeterClock.encode (DateTime(2024,2,29,0,0,1)))[2..],read)
    Assert.Equal(4L,d.Sent)

[<Theory>]
[<InlineData(0)>]
[<InlineData(1)>]
let separateProtection auth =
    use profile = isolatedProfile()
    let m = Counters.initialize {keyed auth with Suite0=true}
    use fleet = new Fleet(path())
    let _,port = server fleet (securedFile m)
    use tcp = connect port
    let c = highClient InterfaceType.WRAPPER m
    let run = login tcp c
    let item = Objects.GXDLMSRegister(Cosem.energy)
    Assert.Equal(1234,unbox<int> (run (c.Read(item,2))).Value)

[<Fact>]
let concurrentCounters () =
    use profile = isolatedProfile()
    let m = Counters.initialize {keyed 5 with Suite0=true}
    let file = securedFile m
    let savedPath = path()
    use fleet = new Fleet(savedPath)
    let d,port = server fleet file
    use a = connect port
    use b = connect port
    let c = highClient InterfaceType.WRAPPER m
    let w = handshake a c
    let h = highClient InterfaceType.HDLC m
    h.Ciphering.InvocationCounter <- c.Ciphering.InvocationCounter
    let hd = handshake b h
    let item = Objects.GXDLMSRegister(Cosem.energy)
    let read run (client:GXDLMSSecureClient) =
        let result:GXReplyData = run (client.Read(item,2))
        Assert.Equal(1234,unbox<int> result.Value)
    read hd h
    c.Ciphering.InvocationCounter <- h.Ciphering.InvocationCounter
    read w c
    let top = Counters.current m true
    d.Close().GetAwaiter().GetResult()
    use restored = new Fleet(savedPath)
    restored.Devices[0].Open()
    use fresh = connect port
    let next = highClient InterfaceType.WRAPPER m
    next.Ciphering.InvocationCounter <- c.Ciphering.InvocationCounter
    read (handshake fresh next) next
    Assert.True(Counters.current m true>top)

[<Fact>]
let permissions () =
    let m = secureMaster 6
    let low = (lls()).Options.Iec.Masters[1]
    let file = securedFile m
    let iec = {file.Options.Iec with Masters=[|Access.guest;low;m|]}
    use fleet = new Fleet(path())
    let _,port = server fleet {file with Options={file.Options with Iec=iec}}
    for master in iec.Masters do
        use tcp = connect port
        let c = clientFor InterfaceType.WRAPPER
        c.ClientAddress <- master.Client
        c.Authentication <- enum<Authentication> master.Auth
        c.Password <- Access.unlock master.Secret |> Option.defaultValue [||]
        let run = if master.Auth>1 then handshake tcp c else login tcp c
        let entries = discover c run
        let r = entries.FindByLN(ObjectType.Register,Cosem.energy)
        Assert.Equal((if master.Auth=0 then AccessMode.Read else AccessMode.ReadWrite),r.GetAccess 2)
        Assert.Equal((if master.Auth>1 then MethodAccessMode.Access else MethodAccessMode.NoAccess),r.GetMethodAccess 1)
        let direct (p:byte[][]) =
            tcp.GetStream().Write p[0]
            (wrapperReply tcp)[11]
        Assert.Equal((if master.Auth=0 then 3uy else 0uy),direct (setInt c Cosem.energy 1236))
        Assert.Equal((if master.Auth>1 then 0uy else 3uy),direct ((Objects.GXDLMSRegister(Cosem.energy)).Reset c))

[<Fact>]
let badSecurity () =
    use profile = isolatedProfile()
    let m = Counters.initialize {keyed 5 with Suite0=true}
    let meter = Meter(settings (JsonSerializer.Serialize (securedFile m)))
    meter.Watch("00010000",0)
    let a = Association(meter,m.Client)
    for wrong in ["title";"key";"authentication"] do
        let c = highClient InterfaceType.WRAPPER m
        match wrong with
        | "title" -> c.Ciphering.SystemTitle <- Wire.hex "4142434445464749"
        | "key" -> c.Ciphering.BlockCipherKey <- Array.zeroCreate 16
        | _ -> c.Ciphering.AuthenticationKey <- Array.zeroCreate 16
        let p = (c.AARQRequest())[0]
        Assert.True((a.Handle p[8..]).IsNone)
        Assert.Equal(-1L,Counters.current m false)
    let good = highClient InterfaceType.WRAPPER m
    Assert.True((a.Handle ((good.AARQRequest())[0] |> Array.skip 8)).IsSome)
    let row,_,points = meter.Trace().Value
    Assert.Equal("12.34",row.Values[0])
    Assert.Equal(2,points.Length)

[<Fact>]
let tariffsAndReset () =
    let rates =
        [| for g in 0..2 do
               for t in 0..4 do preset $"000{g}0{t}00" $"{g+1}.{t}1" |]
    let name = "1.0.1.8.1.255"
    let file = withMethods {initial with Rows=rates} [|{Obis.standard 3 name 1 with Minimum=1}|]
    let meter = Meter(settings (JsonSerializer.Serialize file))
    let read n =
        let data = Cosem.read meter 1 3 n 2 |> Result.defaultValue [||]
        IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,1))
    for g in 1..2 do
        for t in 0..4 do
            Assert.Equal((g+1)*100+t*10+1,read $"1.0.{g}.8.{t}.255")
    Assert.Equal(0uy,Cosem.action meter 1 3 name 1 (Wire.hex "010F00"))
    Assert.Equal(0,read name)
    Assert.Equal(201,read Cosem.energy)
    Assert.Equal(221,read "1.0.1.8.2.255")
    Assert.Equal(311,read "1.0.2.8.1.255")
    Assert.Equal(4uy,Cosem.action meter 3 3 name 2 [|0uy|])
    Assert.Equal(3uy,Cosem.write meter 3 3 name 2 (Wire.hex "0500000001"))
    meter.Set (preset "00010000" "999999.99")
    Assert.Equal(99999999,read Cosem.energy)

[<Fact>]
let dataAndValidation () =
    let raw = {second with Class=1;Field=2;Ln="1.0.99.3.0.255";Kind="Hex2";Scale=0;Unit=0}
    let number = {raw with Field=0;Kind="UInt8";Ln="1.0.99.1.0.255"}
    let iec = {custom.Options.Iec with Mappings=[|raw;number;second|]}
    let file = writable (writable {custom with Options={custom.Options with Iec=iec}} number.Ln) raw.Ln
    let meter = Meter(settings (JsonSerializer.Serialize file))
    Assert.Equal(0uy,Cosem.write meter 1 1 raw.Ln 2 (Wire.hex "0902DEAD"))
    Assert.Equal(0uy,Cosem.write meter 1 1 number.Ln 2 (Wire.hex "0500000009"))
    Assert.Equal(12uy,Cosem.write meter 1 1 number.Ln 2 (Wire.hex "0500000100"))
    Assert.Equal<string>([|"9";"220.1";"DEAD"|],meter.Rows[0].Values)
    for invalid in [{raw with Ln="0.0.1.0.0.255"};{raw with Ln="0.2.256.0.1.255"};{raw with Class=3}] do
        Assert.Throws<InvalidOperationException>(fun () -> Obis.validate [|invalid|]) |> ignore
    let reset = Obis.standard 3 second.Ln 1
    for invalid in [[|reset;reset|];[|{reset with Source=multi.Id}|]] do
        Assert.Throws<InvalidOperationException>(fun () -> Obis.validateMethods invalid) |> ignore
    Assert.True(Result.isError (Cosem.resolve meter {second with Scale=0}))
    Assert.True(Result.isError (Cosem.resolve meter {second with Scale= -16}))

[<Fact>]
let calibrateRunningClock () =
    let mutable now = 100000L
    let m = Meter(settings (JsonSerializer.Serialize timed),fun () -> now)
    m.Configure {m.Options with ClockEpoch=1L}
    now <- now+3000L
    Assert.True(Result.isOk (m.Context.WriteValue MeterClock.time (Wire.hex "595923")))
    now <- now+2000L
    Assert.True((m.Clock=Ok (DateTime(2024,3,1,0,0,1))))
    m.Set (preset MeterClock.time "030405")
    now <- now+1000L
    Assert.True((m.Clock=Ok (DateTime(2024,3,1,3,4,6))))
    let set = Cosem.write m 1 8 Obis.clock 2
    let shift = Cosem.action m 1 8 Obis.clock 6
    let dt = DateTime(2026,12,31,23,59,58)
    Assert.Equal(0uy,set (MeterClock.encode dt))
    Assert.Equal(12uy,shift (Wire.hex "011100"))
    Assert.Equal(0uy,shift (Wire.hex "01100004"))
    now <- now+1000L
    Assert.True((m.Clock=Ok (dt.AddSeconds 5.)))
    Assert.Equal(0uy,shift (Wire.hex "0110FFFA"))
    Assert.True((m.Clock=Ok (dt.AddSeconds -1.)))

[<Fact>]
let distinctPhaseValues () =
    let meter = Meter(settings "")
    let cases =
        [ "0201",[32;52;72],1,"220.1",2201,-1,35
          "0202",[31;51;71],1,"12.345",12345,-3,33
          "0203",[16;36;56;76],0,"-12.3456",-123456,-1,27
          "0204",[131;151;171;191],0,"-10.4321",-104321,-1,29
          "0205",[9;29;49;69],0,"12.3456",123456,-1,28
          "0206",[13;33;53;73],0,"-0.987",-987,-3,255 ]
    for prefix,codes,first,value,raw,scale,unit in cases do
        for index,code in List.indexed codes do
            let id = $"{prefix}0{index+first}00"
            let ln = $"1.0.{code}.7.0.255"
            meter.Set (preset id value)
            let get attr = Cosem.read meter 1 3 ln attr |> Result.defaultValue [||]
            Assert.Equal(raw,IPAddress.NetworkToHostOrder(BitConverter.ToInt32(get 2,1)))
            Assert.Equal<byte>([|2uy;2uy;15uy;byte scale;22uy;byte unit|],get 3)
            meter.Set (preset id "0")
    meter.Set (preset "02800002" "50.01")
    let hz = Cosem.read meter 1 3 "1.0.14.7.0.255" 2 |> Result.defaultValue [||]
    Assert.Equal(5001,IPAddress.NetworkToHostOrder(BitConverter.ToInt32(hz,1)))

[<Fact>]
let aliasRepair () =
    use fleet = new Fleet(path())
    let alias = {second with Ln="1.0.99.5.0.255"}
    let file = writable custom second.Ln
    let iec = {file.Options.Iec with Mappings=[|second;alias|]}
    let file = {file with Options={file.Options with Iec=iec}}
    let d,port = server fleet file
    let check () =
        use tcp = connect port
        let c = clientFor InterfaceType.WRAPPER
        let run = login tcp c
        run (setInt c second.Ln 2203) |> ignore
        Assert.Equal(2203,unbox<int> (run (c.Read(Objects.GXDLMSRegister(alias.Ln),2))).Value)
    check()
    d.Close().GetAwaiter().GetResult()
    d.Release()
    configure d {file with Rows=[||]}
    d.Open()
    use tcp = connect port
    let c = clientFor InterfaceType.WRAPPER
    let entries = discover c (login tcp c)
    Assert.Null(entries.FindByLN(ObjectType.Register,alias.Ln))
    d.Close().GetAwaiter().GetResult()
    d.Release()
    configure d file
    d.Open()
    check()
