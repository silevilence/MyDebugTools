module SetTests

open System
open System.Text.Json
open Gurux.DLMS
open Gurux.DLMS.Enums
open MyDebugTools.Devices
open MyDebugTools.Devices.Meter
open IecTests
open MeterInterop
open Xunit

let octets =
    {second with Class=1;Ln="1.0.99.1.0.255";Source="12345678";Field=0;Kind="Hex188";Scale=0;Unit=0}
let testFile master =
    let row = {Id=octets.Source;Name="长字段";Types=[|octets.Kind|];Values=[|String('0',376)|]}
    let iec = {initial.Options.Iec with Mappings=[|octets|];Masters=[|master|]}
    writable {initial with Rows=Array.append initial.Rows [|row|];Options={initial.Options with Iec=iec}} octets.Ln

[<Theory>]
[<InlineData(InterfaceType.WRAPPER,false)>]
[<InlineData(InterfaceType.HDLC,false)>]
[<InlineData(InterfaceType.WRAPPER,true)>]
[<InlineData(InterfaceType.HDLC,true)>]
let guruxBlocks mode suite =
    use profile = isolatedProfile()
    let m = if suite then Counters.initialize {keyed 6 with Suite0=true} else Access.guest
    use fleet = new Fleet(DeviceTests.path())
    let d,port = server fleet (testFile m)
    use tcp = connect port
    let c = if suite then highClient mode m else clientFor mode
    c.MaxReceivePDUSize <- 96us
    if mode=InterfaceType.HDLC then
        c.HdlcSettings.MaxInfoTX <- 48us
        c.HdlcSettings.MaxInfoRX <- 48us
    let run = if suite then handshake tcp c else login tcp c
    Assert.True(c.NegotiatedConformance.HasFlag Conformance.BlockTransferWithSetOrWrite)
    let value = Array.init 188 byte
    let item = Objects.GXDLMSData(octets.Ln)
    item.SetDataType(2,DataType.OctetString)
    item.Value <- value
    let packets = c.Write(item,2)
    Assert.True(packets.Length>=3)
    for i,packet in Array.indexed packets do
        if mode=InterfaceType.WRAPPER then
            Assert.Equal((if suite then 0xC9uy else 0xC1uy),packet[8])
            if not suite then Assert.Equal((if i=0 then 2uy else 3uy),packet[9])
        let reply = GXReplyData()
        tcp.GetStream().Write packet
        let response = if mode=InterfaceType.HDLC then hdlcReply tcp else wrapperReply tcp
        Assert.True(c.GetData(response,reply,GXReplyData()),hex response)
        Assert.Equal(0s,reply.Error)
        let stored = MeterConfig.load (d.Get "Settings:devices.meter")
        let raw = stored.Rows |> Array.find (fun r -> r.Id=octets.Source)
        Assert.Equal((if i=packets.Length-1 then hex value else String('0',376)),raw.Values[0])
    Assert.Equal<byte>(value,unbox<byte[]> (run (c.Read(item,2))).Value)

let meterFor file = Meter(MeterTests.settings (JsonSerializer.Serialize<MeterFile> file))
let session meter =
    let a = Association(meter,16)
    let run request = (a.Handle (bytes request)).Value |> hex
    Assert.StartsWith("61",run aarq)
    run

let descriptor = "00030100010800FF0200"
let first = "C102C1"+descriptor+"0000000001020500"
let more = "C103C100000000020100"
let last = "C103C101000000030204D3"
let read (m:Meter) = (m.Find "00010000").Value.Values[0]

[<Fact>]
let isolatedAndIdempotent () =
    let m = meterFor writableMeter
    m.Watch("00010000",0)
    let a,b = session m,session m
    Assert.Equal("C502C100000001",a first)
    Assert.Contains("尚未写入",m.Diagnostic)
    Assert.Equal("C501C112",b more)
    Assert.Contains("从首块重发",m.Diagnostic)
    Assert.Equal("C501C212",a (more.Replace("C103C1","C103C2")))
    Assert.Equal("C503C11300000003",a last)
    Assert.Contains("请发送第 2 块",m.Diagnostic)
    Assert.Equal("C502C100000002",a more)
    Assert.Equal("C502C100000002",a more)
    Assert.Equal("12.34",read m)
    Assert.Equal("C503C10000000003",a last)
    Assert.Contains("已写入 1 项",m.Diagnostic)
    Assert.Equal("12.35",read m)
    let _,_,points = m.Trace().Value
    Assert.Equal(3,points.Length)
    m.Set (preset "00010000" "17.00")
    Assert.Equal("C501C112",a last)
    Assert.Equal("17.00",read m)

[<Fact>]
let rejectInvalidBlocks () =
    let m = meterFor writableMeter
    let run = session m
    let denied = session (meterFor initial)
    Assert.Equal("C501C103",denied first)
    for malformed in [more+"AA";more[..more.Length-3];"C103C10100000002820100AA"] do
        run first |> ignore
        Assert.Equal("C501C10C",run malformed)
        Assert.Equal("C501C112",run more)
    run first |> ignore
    Assert.Equal("C503C10C00000002",run "C103C10100000002020004")
    run first |> ignore
    Assert.Equal("C503C11100000002",run ("C103C1000000000281BE"+String('0',380)))
    for stop in [release;aarq] do
        run first |> ignore
        run stop |> ignore
        if stop=release then run aarq |> ignore
        Assert.Equal("C501C112",run more)
    let mutable now = 0L
    let a = Association(m,16,fun () -> now)
    let send p = (a.Handle (bytes p)).Value |> hex
    send aarq |> ignore
    send first |> ignore
    now <- 61000L
    Assert.Equal("D80101",send more)
    send aarq |> ignore
    Assert.Equal("C501C112",send more)
    run (aarq.Replace("621E5D","62105D")) |> ignore
    Assert.Equal("C501C103",run first)
    Assert.Equal("C501C100",run (set.Replace("04D3","04D2")))
    Assert.Equal("12.34",read m)

let two =
    writable {writableMeter with Rows=Array.append initial.Rows [|preset "02010100" "0"|]} "1.0.32.7.0.255"

[<Fact>]
let lists () =
    let m = meterFor two
    let run = session m
    let targets = "02"+descriptor+"00030100200700FF0200"
    let payload = "0205000004D30500000899"
    Assert.Equal("C501C10C",run ("C104C1"+targets+payload[..17]))
    Assert.Equal("12.34",read m)
    Assert.Equal("C502C100000001",run ("C105C1"+targets+"000000000106"+payload[..11]))
    Assert.Equal("12.34",read m)
    Assert.Equal("C504C102000000000002",run ("C103C1010000000205"+payload[12..]))
    Assert.Equal("12.35",read m)
    Assert.Equal("220.1",(m.Find "02010100").Value.Values[0])
    Assert.Equal("C505C1020000",run ("C104C1"+targets+"0205000004D2050000089A"))
    Assert.Equal("12.34",read m)
    Assert.Equal("220.2",(m.Find "02010100").Value.Values[0])
    Assert.Equal("C505C1020003",run ("C104C1"+targets.Replace("200700FF0200","200700FF0100")+payload))
    Assert.Contains("已写入 1/2 项，第 2 项",m.Diagnostic)
    Assert.Contains("写入权限",m.Diagnostic)

let references (items:Objects.GXDLMSObject list) =
    Collections.Generic.List<_>(items |> List.map (fun item -> Collections.Generic.KeyValuePair(item,2)))

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let guruxList longList =
    use fleet = new Fleet(DeviceTests.path())
    let file = writable (testFile Access.guest) Cosem.energy
    let d,port = server fleet file
    use tcp = connect port
    let c = clientFor InterfaceType.WRAPPER
    c.MaxReceivePDUSize <- 96us
    let run = login tcp c
    let item = Objects.GXDLMSData(octets.Ln)
    item.SetDataType(2,DataType.OctetString)
    let value = Array.init 188 byte
    item.Value <- value
    let energy = Objects.GXDLMSRegister(Cosem.energy)
    energy.SetDataType(2,DataType.Int32)
    energy.Value <- 1235
    let items = if longList then references [energy;item] else references [energy]
    let frames = c.WriteList items
    Assert.Equal(longList,frames.Length>1)
    for i,p in Array.indexed frames do
        let reply = GXReplyData()
        tcp.GetStream().Write p
        let response = wrapperReply tcp
        Assert.True(c.GetData(response,reply,GXReplyData()),hex response)
        Assert.Equal(0s,reply.Error)
        if i<frames.Length-1 then Assert.Equal("12.34",read (Meter(MeterTests.settings (d.Get "Settings:devices.meter"))))
    Assert.Equal(1235,unbox<int> (run (c.Read(energy,2))).Value)
    if longList then Assert.Equal<byte>(value,unbox<byte[]> (run (c.Read(item,2))).Value)
    let result = (run (c.ReadList items)).Value :?> System.Collections.IList
    Assert.Equal(1235,unbox<int> result[0])
    if longList then Assert.Equal<byte>(value,unbox<byte[]> result[1])

[<Fact>]
let blockClockAndInvalidatedTarget () =
    let meter = meterFor timed
    let run = session meter
    let before = meter.Clock
    Assert.Equal("C502C100000001",run "C102C100080000010000FF0200000000000106090C07E80C1F")
    Assert.True((meter.Clock=before))
    Assert.Equal("C503C10000000002",run "C103C101000000020802173B3A00800000")
    Assert.True((meter.Clock=Ok (DateTime(2024,12,31,23,59,58))))
    let other = meterFor writableMeter
    let write = session other
    write first |> ignore
    write more |> ignore
    other.Remove "00010000"
    Assert.Equal("C503C10400000003",write last)
    Assert.True((other.Find "00010000").IsNone)

[<Fact>]
let perAttributeResults () =
    let m = meterFor writableMeter
    let run = session m
    let serial = "00010000600100FF0200"
    let targets = "02"+descriptor+serial
    let data = "0205000004D30902ABCD"
    Assert.Equal("C505C1020003",run ("C104C1"+targets+data))
    Assert.Equal("12.35",read m)
    Assert.Equal("000000000001",m.Options.Address)
    Assert.Equal("C503C10000000001",run ("C102C1"+descriptor+"01000000010505000004D2"))
    Assert.Equal("12.34",read m)

[<Fact>]
let wrapperNegotiation () =
    use fleet = new Fleet(DeviceTests.path())
    let _,port = server fleet initial
    use tcp = connect port
    tcp.GetStream().Write(wrapper aarq)
    Assert.Equal("000100010010002B6129A109060760857405080101A203020100A305A103020100BE10040E0800065F1F0400001A1910000007",
                 hex (wrapperReply tcp))
