module AnalyzerTests

open System
open System.Threading
open Xunit
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open MyDebugTools.Devices.Analysis
open MyDebugTools.Host

let sample = "68 39 02 50 79 08 13 68 11 04 33 32 35 33 D1 16"
let analyze parser text = Analysis.run parser Map.empty CancellationToken.None text
let single parser text = (analyze parser text).Frames |> Array.exactlyOne
let read = single Read645.parser

[<Fact>]
let SampleA () =
    use host = new Host()
    host.Add {Id=AnalyzerPoint.Page;Title="协议解析";Core=false;Create=fun () -> AnalyzerPlugin()}
    host.Enable AnalyzerPoint.Page
    Assert.Equal("parser",host.Interfaces.Head.Points.Head.Id)
    for prefix in ["";"FE fe "] do
        let frame = read (prefix+sample.ToLowerInvariant().Replace(" ","\t\n"))
        let result = frame.Result
        Assert.Equal(ParseStatus.Success,result.Status)
        Assert.Equal((if prefix="" then 16 else 18),result.Length)
        let list = Analysis.copyFields result
        for value in ["主站下行";"130879500239";"D7=0";"00 FF 02 00";"0002FF00";"当前反向有功电能数据块";"计算 D1"] do
            Assert.Contains(value,list)
        Assert.DoesNotContain("0.00",list)
        let field = result.Fields |> List.find (fun f -> f.Name="地址域")
        Assert.Equal(prefix.Length+4,frame.Range field.Start field.Length |> fst)

[<Fact>]
let Stream () =
    let text = "AA\n"+sample.Replace("D1","D0")+sample+sample+"99 68 02"
    let frames = (analyze Read645.parser text).Frames
    Assert.Equal<int>([|0;1;17;33;49;50|],frames |> Array.map _.Offset)
    Assert.Equal<ParseStatus>([|ParseStatus.Unknown;ParseStatus.Error;ParseStatus.Success;ParseStatus.Success;ParseStatus.Unknown;ParseStatus.Incomplete|],frames |> Array.map _.Result.Status)
    Assert.Equal("CS 期望 D1，实收 D0",frames[1].Result.Problems.Head.Message)
    Assert.Equal(text.IndexOf("D0"),fst (frames[1].Range 14 1))
    for value,at in ["68\n 1",4;"68 g1",3;"6 8",0] do
        Assert.Equal(at,(analyze Read645.parser value).Error.Value |> fst)
    let mismatch = analyze Read645.parser (sample.Replace("04","20")+sample)
    Assert.Equal(ParseStatus.Error,mismatch.Frames[0].Result.Status)
    Assert.Equal(ParseStatus.Success,mismatch.Frames[1].Result.Status)
    Assert.Throws<OperationCanceledException>(fun () -> Analysis.run Read645.parser Map.empty (CancellationToken true) sample |> ignore) |> ignore

let describe frame = (read frame).Result |> Analysis.copyFields

[<Fact>]
let Messages () =
    let meter = Meter(MeterTests.settings "")
    meter.Set (IecTests.preset "00000000" "12.34")
    meter.Watch("00000000",0)
    let values () = let _,_,points = meter.Trace().Value in Array.map snd points
    let before = values()
    let received = "6801000000000068910833333333674533334816"
    match Dlt645.probe meter.Context (ReadOnlyMemory (Convert.FromHexString MeterTests.readEnergy)) with
    | MeterFrame.Complete(_,respond) -> Assert.Equal(received,Convert.ToHexString (respond()).Value)
    | _ -> failwith "读请求未被识别"
    Assert.Contains("12.34",describe received)
    for _ in 1..2 do
        let parsed = read MeterTests.writeEnergy
        Assert.True(parsed.Result.Sensitive)
        let list = Analysis.copyFields parsed.Result
        Assert.Contains("123456.78",list)
        Assert.DoesNotContain("33 33 33 33 33 33",list)
        Assert.Contains("••",list)
    Assert.Equal<float>(before,values())
    Assert.Contains("000000000001",describe MeterTests.address)
    Assert.DoesNotContain("数据标识",describe MeterTests.ack)
    Assert.Contains("密码",describe "6801000000000068D40137DD16")
    let block = read "6801000000000068910A333234353355435553550216"
    Assert.Contains("220.0",Analysis.copyFields block.Result)

[<Fact>]
let Isolation () =
    let good = (read sample).Result
    for broken in [fun () -> {good with Length=0}
                   fun () -> {good with Length=99}
                   fun () -> {good with Xml=Some "<broken>"}
                   fun () -> failwith "do not disclose"] do
        let parser = Analysis.definition "bad" "测试" false (fun _ input ->
            ParseStep.Frame(if input.Offset=0 then good else broken()))
        let report = analyze parser (sample+sample)
        Assert.Equal(2,report.Frames.Length)
        Assert.Equal(ParseStatus.Success,report.Frames[0].Result.Status)
        Assert.Equal(ParseStatus.Error,report.Frames[1].Result.Status)
        Assert.Contains("bad",report.Frames[1].Result.Summary)
        Assert.DoesNotContain("disclose",report.Frames[1].Result.Summary)
    use host = new Host()
    let mutable registry = Unchecked.defaultof<IParserRegistry>
    let register id reader =
        let plugin =
            {new IDesktopPlugin with
                member _.Activate r =
                    registry <- r :?> IParserRegistry
                    registry.Register reader}
        host.Add {Id=id;Title=id;Core=false;Create=fun () -> plugin}
        host.Enable id
    host.Add {Id=AnalyzerPoint.Page;Title="协议解析";Core=false;Create=fun () -> AnalyzerPlugin()}
    host.Enable AnalyzerPoint.Page
    register "v2" {Read645.parser with Id="v2";MinVersion=2;MaxVersion=2}
    Assert.Contains("要求版本 2，实际版本 1",host.Mismatches("v2").Head)
    Assert.Throws<InvalidOperationException>(fun () -> register "duplicate" Read645.parser) |> ignore
    register "custom" {Read645.parser with Id="custom"}
    let available () = registry.Available(AnalyzerPoint.Page,AnalyzerPoint.Parsers) |> Array.filter (fun (owner,_) -> owner="custom")
    host.Disable AnalyzerPoint.Page
    Assert.Empty(available())
    Assert.Throws<InvalidOperationException>(fun () -> register "squatter" Read645.parser) |> ignore
    host.Enable AnalyzerPoint.Page
    Assert.Single(available()) |> ignore

open System.Xml.Linq
let getB = "C001C1000100002A0000FF0200"
let wrap p = MeterInterop.wrapper p |> Convert.ToHexString
let xml (frame:LocatedFrame) =
    Assert.Equal(ParseStatus.Success,frame.Result.Status)
    let doc = XDocument.Parse(frame.Result.Xml.Value)
    doc.ToString()
let checkB parser text =
    let reference = Gurux.DLMS.GXDLMSTranslator().MessageToXml(Convert.FromHexString(text:string))
    for value in ["GetRequestNormal";"C1";"00002A0000FF"] do Assert.Contains(value,reference)
    let report = analyze parser (text+text)
    Assert.Equal(2,report.Frames.Length)
    for frame in report.Frames do
        let document = xml frame
        for value in ["GetRequestNormal";"C1";"00002A0000FF";"0.0.42.0.0.255";"ClassId";"AttributeId"] do
            Assert.Contains(value,document)

[<Fact>]
let Wrapper () =
    let parser = ReadIec.wrapper
    checkB parser (wrap getB)
    let decode = single parser
    let doc = xml (decode (wrap getB))
    for value in [">16<";">1<";">13<"] do Assert.Contains(value,doc)
    Assert.DoesNotContain("FCS",doc)
    for p in [MeterInterop.aarq;MeterInterop.release;"6303800100";"C401C10103";"C401C1000A033C2622"] do
        xml (decode (wrap p)) |> ignore
    let reply = "0001000100100009C401C10005000004D2"
    Assert.DoesNotContain("OBIS",xml (decode reply))
    let result = analyze parser (wrap MeterInterop.get+reply+wrap "C001"+wrap "FA"+wrap getB)
    Assert.Contains("SourceFrame=\"1\"",xml result.Frames[1])
    Assert.Equal(ParseStatus.Error,result.Frames[2].Result.Status)
    Assert.Equal(ParseStatus.Partial,result.Frames[3].Result.Status)
    Assert.Contains("Wrapper",result.Frames[2].Result.Xml.Value)
    xml result.Frames[4] |> ignore

let link p = MeterInterop.hdlc 0x32 ("E6E600"+p) |> Convert.ToHexString
[<Fact>]
let Hdlc () =
    let sampleB = "7EA0190321326FD8E6E600C001C1000100002A0000FF020012807E"
    let parser = ReadIec.hdlc
    checkB parser sampleB
    let decode = single parser
    let doc = xml (decode sampleB)
    for value in ["6F D8";"12 80";"25";"LLC"] do Assert.Contains(value,doc)
    for ctrl,name in [0x93,"SNRM";0x73,"UA";0x53,"DISC";0x11,"RR"] do
        let result = MeterInterop.hdlc ctrl "" |> Convert.ToHexString |> decode |> xml
        Assert.Contains(name,result)
        Assert.DoesNotContain("LLC",result)
    for bad in [sampleB.Replace("6FD8","6FD7");sampleB.Replace("1280","1281")] do
        let r = (decode bad).Result
        Assert.Equal(ParseStatus.Error,r.Status)
        Assert.DoesNotContain("GetRequestNormal",r.Xml.Value)
    Assert.Equal(ParseStatus.Incomplete,(decode sampleB[..19]).Result.Status)

let segment more control (info:string) =
    let n = info.Length/2+9
    let head = (if more then "A8" else "A0") + n.ToString("X2")+"0321"+control
    let body = head+MeterInterop.crc head+info
    "7E"+body+MeterInterop.crc body+"7E"

[<Fact>]
let Reassembly () =
    let first = segment true "30" ("E6E600"+getB[..11])
    let last = segment false "32" getB[12..]
    let ack = MeterInterop.hdlc 0x31 "" |> Convert.ToHexString
    let run = analyze ReadIec.hdlc
    let frames = (run (first+ack+last)).Frames
    Assert.Equal(3,frames.Length)
    Assert.Contains("SourceFrames=\"1,3\"",xml frames[2])
    Assert.Contains("GetRequestNormal",xml frames[2])
    for s in [first+first+last;last;first+segment false "34" getB[12..]] do
        for f in (run s).Frames do Assert.DoesNotContain("Reassembled",f.Result.Xml.Value)
    let meter = Meter(MeterTests.settings "")
    meter.Set (IecTests.preset "00010000" "12.34")
    let directory = Cosem.directory meter 1
    let parts = directory |> Array.chunkBySize 32
    let packets = parts |> Array.mapi (fun i part ->
        let final = if i=parts.Length-1 then "01" else "00"
        wrap $"C402C1{final}{i+1:X8}00{part.Length:X2}{Convert.ToHexString part}")
    let blocks data = (analyze ReadIec.wrapper (String.concat "" data)).Frames |> Array.last
    let doc = xml (blocks packets)
    for token in ["Reassembled";"Array";"Structure";"0100010800FF"] do Assert.Contains(token,doc)
    for incomplete in [packets[1..];Array.append [|packets[0]|] packets] do
        Assert.DoesNotContain("Reassembled",(blocks incomplete).Result.Xml.Value)

let modes = [ReadIec.wrapper,wrap;ReadIec.hdlc,link]
[<Fact>]
let Changes () =
    let m = SetTests.meterFor MeterInterop.writableMeter
    let original = m.Export(),m.Clock,m.Diagnostic
    for parser,pack in modes do
        let view p = single parser (pack p) |> xml
        for p,token in [MeterInterop.set,"12.35";MeterInterop.reset,"清零"
                        "C101C100010100630100FF020009020ABC","0ABC"
                        "C101C100080000010000FF0200090C07EA0C10030D0A0000800000","2026-12-16"
                        "C301C100080000010000FF060110FF88","-120"
                        "C301C100080000010000FF0601100078","120"
                        "C301C100010100630100FF0701050000002A",">42<"
                        "C701C100010009020ABC","0ABC";"C501C103","拒绝访问"
                        "C701C10400","对象或方法";"C501C100","成功"] do
            Assert.Contains(token,view p)
            Assert.Contains(token,view p)
        Assert.DoesNotContain("Target",view "C501C100")
        let frames = (analyze parser (pack SetTests.first+pack SetTests.more+pack SetTests.last)).Frames
        Assert.Contains("1235",xml frames[2])
    Assert.True((original = (m.Export(),m.Clock,m.Diagnostic)))

[<Fact>]
let Authentication () =
    for auth,mechanism in [1,"LLS";2,"HLS-AES";6,"HLS-SHA256";5,"HLS-GMAC"] do
        let master = IecTests.secureMaster auth
        let c = IecTests.clientFor Gurux.DLMS.Enums.InterfaceType.WRAPPER
        c.Authentication <- enum<Gurux.DLMS.Enums.Authentication> auth
        c.Ciphering.SystemTitle <- Convert.FromHexString master.Caller
        c.Password <- IecTests.password
        let request = (c.AARQRequest())[0] |> Array.skip 8 |> Convert.ToHexString
        for parser,pack in modes do
            let frame = single parser (pack request)
            Assert.Contains(mechanism,xml frame)
            Assert.DoesNotContain(Convert.ToHexString IecTests.password,xml frame)
            if auth=1 then Assert.True(frame.Result.Sensitive)
            let challenge = single parser (pack "C301C1000F0000280000FF0101090401020304")
            Assert.Contains("HLS",xml challenge)
            let failed = single parser (pack "6117A109060760857405080101A203020101A305A10302010D")
            Assert.Contains("拒绝",xml failed)
            let protectedFrame = single parser (pack "C812300000000755000000000000000000000000")
            Assert.Equal(ParseStatus.Partial,protectedFrame.Result.Status)
            let outer = protectedFrame.Result.Xml.Value
            for token in ["SecurityControl";"Counter";"Ciphertext";"缺少";"认证标签"] do Assert.Contains(token,outer)

[<Fact>]
let Suite0 () =
    let block,auth = "00112233445566778899AABBCCDDEEFF","102132435465768798A9BACBDCEDFE0F"
    let title = "4D53542D54455354"
    let options = Map.ofList ["title",title;"block",block;"auth",auth]
    let meter = {Access.guest with Responder=title;BlockKey=Access.protect (Wire.hex block);AuthKey=Access.protect (Wire.hex auth)}
    for parser,pack in modes do
        let decode config bytes =
            let report = Analysis.run parser config CancellationToken.None (pack (Convert.ToHexString(bytes:byte[])))
            let frame = Assert.Single report.Frames
            let text = frame.Result.Xml.Value
            Assert.DoesNotContain(block,text)
            Assert.DoesNotContain(auth,text)
            text
        for p,token in [getB,"GetRequest";MeterInterop.set,"SetRequest";MeterInterop.reset,"ActionRequest"
                        "C401C10005000004D2","GetResponse";"C501C100","SetResponse";"C701C10000","ActionResponse"] do
            let bytes = Wire.hex p
            let packet = Gcm.protect meter (bytes[0]+8uy) 7u bytes
            let good = decode options packet
            Assert.Contains("Decrypted",good)
            Assert.Contains(token,good)
            Assert.Equal(good,decode options packet)
            for bad in [Map.empty;options.Add("block","abc");options.Add("title",String('0',16))
                        options.Add("auth",String('0',32));options.Add("block",String('0',32))] do
                let text = decode bad packet
                Assert.DoesNotContain("Decrypted",text)
                Assert.DoesNotContain(token,text)
            Assert.DoesNotContain("Decrypted",decode options packet[..packet.Length-2])
            packet[packet.Length-1] <- packet[packet.Length-1] ^^^ 1uy
            Assert.Contains("校验失败",decode options packet)

[<Fact>]
let Recovery () =
    let damaged = sample.Replace("04","14")
    let result = analyze Read645.parser (damaged+sample)
    Assert.Equal(2,result.Frames.Length)
    Assert.Equal(ParseStatus.Error,result.Frames[0].Result.Status)
    Assert.Equal(ParseStatus.Success,result.Frames[1].Result.Status)
    let partial = single ReadIec.wrapper (wrap "6002A100")
    Assert.Equal(ParseStatus.Error,partial.Result.Status)
    let segmented = segment true "30" "E6E600C812300000000755"+segment false "32" "000000000000000000000000"
    let encrypted = (analyze ReadIec.hdlc segmented).Frames[1]
    Assert.Equal(ParseStatus.Partial,encrypted.Result.Status)
    let request = wrap ("C003C102"+SetTests.descriptor+SetTests.descriptor)
    let response = (wrap "C402C1010000000100070200112A001107").Replace("000100100001","000100010010")
    let doc = xml (analyze ReadIec.wrapper (request+response)).Frames[1]
    Assert.Contains(">42<",doc)
    Assert.Contains(">7<",doc)

[<Fact>]
let OfflineDuringAuthenticatedSession () =
    use profile = IecTests.isolatedProfile()
    let m = Counters.initialize {IecTests.keyed 6 with Suite0=true}
    use fleet = new MyDebugTools.Devices.Fleet(DeviceTests.path())
    let device,port = IecTests.server fleet (IecTests.securedFile m)
    use tcp = IecTests.connect port
    let client = IecTests.highClient Gurux.DLMS.Enums.InterfaceType.WRAPPER m
    let run = IecTests.handshake tcp client
    let register = Gurux.DLMS.Objects.GXDLMSRegister(Cosem.energy)
    let actual () = unbox<int> (run (client.Read(register,2))).Value
    let original = actual()
    let requests = [IecTests.setInt client Cosem.energy 99;register.Reset client]
    let key s = Access.unlock s |> Option.get |> Convert.ToHexString
    let parameters = Map.ofList ["title",m.Caller;"block",key m.BlockKey;"auth",key m.AuthKey]
    let state () =
        (device.Running,device.Summary,device.Sent,device.Received,device.LogVersion,
         device.Get("Settings:devices.meter"),Counters.current m true,Counters.current m false)
    DeviceTests.wait (fun () -> device.Sent>=3L)
    let initial = state()
    for _ in 1..2 do
        for packet in requests |> Array.concat do
            let frame = Analysis.run ReadIec.wrapper parameters CancellationToken.None (Convert.ToHexString packet)
            Assert.Contains("Decrypted",xml (Array.exactlyOne frame.Frames))
        for parser,pack in modes do
            for apdu in [MeterInterop.set;MeterInterop.reset;"C301C100080000010000FF0601100078"] do
                single parser (pack apdu) |> xml |> ignore
    Assert.True((initial=state()))
    Assert.Equal(original,actual())

[<Fact>]
let PartiallyKnownFrames () =
    for request in ["6801000000000068110434343434B616";"68010000000000681F00F016"] do
        let frame = read request
        Assert.Equal(ParseStatus.Partial,frame.Result.Status)
        Assert.Contains("校验成功",Analysis.copyFields frame.Result)
        Assert.Contains("未知",frame.Result.Problems.Head.Message)
    let phases = read "6801000000000068910A33323435335532555355F116"
    Assert.Equal(ParseStatus.Partial,phases.Result.Status)
    Assert.Contains("非法 BCD",phases.Result.Problems.Head.Message)
    for v in ["220.0";"无法解码";"222.0"] do Assert.Contains(v,Analysis.copyFields phases.Result)
    let get = wrap MeterInterop.get
    let reply = "0001000100100009C401C10005000004D2"
    let ambiguous = analyze ReadIec.wrapper (get+get+reply)
    Assert.DoesNotContain("SourceFrame",xml ambiguous.Frames[2])

[<Fact>]
let LogInput () =
    let a = sample.Replace(" ","")
    let log = "监控 | 2026-12-16 10:05:03.123 | COM3 9600 8N1 | TX:\r\n"+sample.Replace("11 04","11\r\n04")+
              "   校验 OK 16 字节\r\n奇怪前缀[0007]! =>"+a+" || "+a+" <---END"
    let frames = (analyze Read645.parser log).Frames
    Assert.Equal(3,frames.Length)
    for f in frames do
        Assert.Equal(a,Convert.ToHexString f.Raw)
        Assert.Equal(ParseStatus.Success,f.Result.Status)
    Assert.Equal(log.IndexOf("33 32"),fst(frames[0].Range 10 4))
    Assert.Equal(log.LastIndexOf(a),fst(frames[2].Range 0 16))
    let h = link getB
    let punctuated = h |> Seq.chunkBySize 2 |> Seq.map (fun pair -> "0x"+String pair) |> String.concat ", "
    let hdlc = "foo [172.31.0.1:4059 -> 10.1.0.5:6001] RX <"+punctuated+"> trailing 7E 01 02"
    Assert.Equal(h,Convert.ToHexString (single ReadIec.hdlc hdlc).Raw)
    let w = wrap getB
    let entry:MyDebugTools.Devices.Entry =
        {Time=DateTimeOffset.Now;Kind="接收";Peer="127.0.0.1:4296";Bytes=Convert.FromHexString w}
    let text = entry.Format(false)+"\n~ 00:01:12.000 [id=0x11] 00 01 00 00 EE 00 FF FF | "+w+" //OK"
    let result = analyze ReadIec.wrapper text
    Assert.Equal(2,result.Frames.Length)
    for frame in result.Frames do Assert.Contains("GetRequestNormal",xml frame)
    let corrupted = "TX: "+sample.Replace("32","G1")
    Assert.Empty((analyze Read645.parser corrupted).Frames)
    let bad = single Read645.parser ("--> "+sample.Replace("D1","D0")+" <--")
    Assert.Equal(ParseStatus.Error,bad.Result.Status)

[<Fact>]
let LogFormats () =
    let h = link getB
    let spaced = Analysis.hex (Convert.FromHexString h)
    let dumps =
        [ "0000: "+spaced[..23]+"\n0008: "+spaced[24..]
          "任意字段=ab; data"+h+"end"
          "👀 packet("+spaced.Replace(" ","-")+") | 123.45"
          "{ \"data\": \"\\x"+spaced.Replace(" ","\\x")+"\" }"
          "TX ["+h[..17]+"\r\n"+h[18..]+"]" ]
    for dump in dumps do
        let result = analyze ReadIec.hdlc dump
        Assert.True((result.Frames.Length=1),dump)
        Assert.Equal(h,Convert.ToHexString result.Frames[0].Raw)
    let run mode = Analysis.runWith mode Read645.parser Map.empty CancellationToken.None ("RX COM8 "+sample)
    Assert.Equal(0,(run InputMode.Hex).Error.Value |> fst)
    for rule in ["(";"";"no match";"(?<data>RX COM8)"] do
        Assert.True((run (InputMode.Pattern rule)).Error.IsSome)
    let capture = (run (InputMode.Pattern "COM8 (.+)")).Frames |> Array.exactlyOne
    Assert.Equal(8,fst (capture.Range 0 1))
    Assert.Contains("COM8",capture.Log.Value)

let blockA = "C402C1000000000100020500"
let blockB = "C402C1010000000200030004D2"
let nestedLog () =
    [segment true "30" ("E6E700"+blockA[..13])
     MeterInterop.hdlc 0x31 "" |> Convert.ToHexString
     segment false "32" blockA[14..]
     segment true "34" ("E6E700"+blockB[..13])
     segment false "36" blockB[14..]]
    |> List.map (fun frame -> "[15:30:10] COM1 RX → "+frame+" <end>")
    |> String.concat "\n"

[<Fact>]
let NestedSources () =
    let frames = (analyze ReadIec.hdlc (nestedLog())).Frames
    let doc = xml frames[4] |> Xml.Linq.XDocument.Parse
    let inner = doc.Descendants(Xml.Linq.XName.Get "Reassembled") |> Seq.last
    Assert.Equal("1,3,4,5",inner.Attribute(Xml.Linq.XName.Get "SourceFrames").Value)
    Assert.Contains("1234",inner.Value)

[<Fact>]
let AssembledMessages () =
    let get parser text = (analyze parser text).Reassembled |> Array.exactlyOne
    let nested = get ReadIec.hdlc (nestedLog())
    Assert.Equal<int>([|1;3;4;5|],nested.Sources)
    Assert.Contains("GET",nested.Title)
    Assert.Contains("1234",nested.Document)
    Assert.Equal("Reassembled",(Xml.Linq.XDocument.Parse nested.Document).Root.Name.LocalName)
    let first = segment true "30" ("E6E600"+getB[..11])
    let last = segment false "32" getB[12..]
    let linkOnly = get ReadIec.hdlc (first+last)
    Assert.Contains("HDLC",linkOnly.Title)
    Assert.Contains("GetRequestNormal",linkOnly.Document)
    let write = get ReadIec.wrapper (wrap SetTests.first+wrap SetTests.more+wrap SetTests.last)
    Assert.Contains("SET",write.Title)
    Assert.Contains("1235",write.Document)
    let a,b = wrap blockA,wrap blockB
    let two = analyze ReadIec.wrapper ("COM4: "+a+"\nCOM6: "+a+"\nCOM4: "+b+"\nCOM6: "+b)
    Assert.Equal(2,two.Reassembled.Length)
    Assert.Equal<int>([|1;3|],two.Reassembled[0].Sources)
    Assert.Equal<int>([|2;4|],two.Reassembled[1].Sources)
    for invalid in [a;a+a+b;b;"COM1: "+a+"\nCOM2: "+b] do
        Assert.Empty((analyze ReadIec.wrapper invalid).Reassembled)
    for invalid in [last;first+first+last;first+last[..last.Length-7]+"00007E"] do
        Assert.Empty((analyze ReadIec.hdlc invalid).Reassembled)

[<Fact>]
let MisleadingHeaders () =
    let w = wrap getB
    for prefix in ["RX 00 01 | ";"RX 00 01 00 10 00 01 ";"[00:01:00:10:00:01:00:02] ";"RX 00 01 00 01 00 10 00 0D "] do
        let frame = single ReadIec.wrapper (prefix+w)
        Assert.Equal(w,Convert.ToHexString frame.Raw)
    let unrelated = "COM1 TX "+wrap blockA+" | COM2 RX "+wrap blockB
    Assert.Empty((analyze ReadIec.wrapper unrelated).Reassembled)
    let same = "com1 TX "+wrap blockA+"\nCOM1 RX "+wrap blockB
    Assert.Single((analyze ReadIec.wrapper same).Reassembled) |> ignore
    let h = link getB
    let shared = analyze ReadIec.hdlc ("RX "+h+h[2..])
    Assert.Equal(2,shared.Frames.Length)
    for frame in shared.Frames do Assert.Equal(h,Convert.ToHexString frame.Raw)

[<Fact>]
let SupersededWrite () =
    let text = [SetTests.first;MeterInterop.set;SetTests.more;SetTests.last] |> List.map wrap |> String.concat ""
    Assert.Empty((analyze ReadIec.wrapper text).Reassembled)

// Independently sealed AES-GCM vectors. Client MST-TEST (6,7), meter METER001 (9,10).
let secureOpen = "603CA109060760857405080103A60A04084D53542D54455354BE230421211F3000000006D466209BE330979C5EE46AE930D1D8180FE173DACBFA439A0DB0"
let secureAccept = "6148A109060760857405080103A203020100A305A103020100A40A04084D45544552303031BE230421281F3000000009F48F17188886D285F76EC3C541C9ABB3A04164811C0A7A49193A"
let secureRead = "C81E300000000787656482B88311FEB52576E7B306218DFCAC3F01FF6488DAA8"
let secureReply = "CC1A300000000AD1D75361F59475F7EA079728D9549692FB57E51762"
let testKeys = Map.ofList ["block","000102030405060708090A0B0C0D0E0F";"auth","D0D1D2D3D4D5D6D7D8D9DADBDCDDDEDF"]
let wrapReply (p:string) = "000100010010"+(p.Length/2).ToString("X4")+p
let linkReply (p:string) =
    let head = "A"+(12+p.Length/2).ToString("X3")+"210330"
    let body = head+MeterInterop.crc head+"E6E700"+p
    "7E"+body+MeterInterop.crc body+"7E"

[<Fact>]
let AutomaticTitles () =
    for parser,request,reply in [ReadIec.wrapper,wrap,wrapReply;ReadIec.hdlc,link,linkReply] do
        // A trace captured on the meter side labels client requests RX.
        let text = "COM7 RX "+request secureOpen+"\nCOM7 TX "+reply secureAccept+
                   "\nCOM7 RX "+request secureRead+"\nCOM7 TX "+reply secureReply
        let run parameters = (Analysis.run parser parameters CancellationToken.None text).Frames
        let frames = run (testKeys.Add("title","  "))
        Assert.Equal(4,frames.Length)
        for i,operation in Array.indexed [|"InitiateRequest";"InitiateResponse";"GetRequestNormal";"GetResponseNormal"|] do
            let doc = xml frames[i]
            Assert.Contains(operation,doc)
            Assert.Contains((if i%2=0 then "AARQ · 帧 1" else "AARE · 帧 2"),doc)
        let fieldValue i name = (XDocument.Parse (xml frames[i])).Descendants(XName.Get name) |> Seq.exactlyOne |> _.Value
        Assert.Equal("4D53542D54455354",fieldValue 0 "CallerTitle")
        Assert.Equal("4D45544552303031",fieldValue 1 "ResponderTitle")
        Assert.Contains("1234",xml frames[3])
        let manual = run (testKeys.Add("title","4D53542D54455354"))
        Assert.Contains("手动填写",xml manual[2])
        Assert.Equal(ParseStatus.Error,manual[3].Result.Status)
        Assert.DoesNotContain("Decrypted",manual[3].Result.Xml.Value)

[<Fact>]
let TitleIsolation () =
    let run parser text = (Analysis.run parser testKeys CancellationToken.None text).Frames |> Array.last
    let last = run ReadIec.wrapper
    let noTitle handshake (frame:LocatedFrame) =
        let doc = frame.Result.Xml.Value
        Assert.Equal(ParseStatus.Partial,frame.Result.Status)
        Assert.Contains("请一并粘贴 "+handshake,doc)
        Assert.DoesNotContain("Decrypted",doc)
    let request,response = wrap secureRead,wrapReply secureReply
    let a,b = wrap secureOpen,wrapReply secureAccept
    Assert.Contains("GetRequestNormal",xml (last (a+request)))
    Assert.Contains("GetResponseNormal",xml (last (b+response)))
    let rejected = wrapReply "6117A109060760857405080101A203020101A305A10302010D"
    for text in [request;b+request;a+rejected+request;a+b+wrap MeterInterop.release+request
                 "COM1: "+a+"\nCOM2: "+request;a+"000100110001"+request[12..]
                 a+b+wrap MeterInterop.aarq+request] do
        noTitle "AARQ" (last text)
    for text in [a+response;a+b+a+response;a+b+wrapReply "6303800100"+response] do
        noTitle "AARE" (last text)
    let start = segment true "30" ("E6E600"+secureOpen[..17])
    let finish = segment false "32" secureOpen[18..]
    Assert.Contains("GetRequestNormal",xml (run ReadIec.hdlc (start+finish+link secureRead)))
    let disconnect = MeterInterop.hdlc 0x53 "" |> Convert.ToHexString
    noTitle "AARQ" (run ReadIec.hdlc (link secureOpen+disconnect+link secureRead))

[<Fact>]
let ReleaseNegotiation () =
    let release = "00010001000100176215800100BE10040E01000000065F1F0400007E1F04B0"
    let response = "00010001000100176315800100BE10040E0800065F1F0400001A1D03AA0007"
    let translator = Gurux.DLMS.GXDLMSTranslator()
    for frame,kind,maximum in [release,"InitiateRequest","1200";response,"InitiateResponse","938"] do
        let reference = translator.MessageToXml(Convert.FromHexString frame)
        let bits = Text.RegularExpressions.Regex.Matches(reference,"ConformanceBit Name=\"([^\"]+)\"") |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.toArray
        let parsed = single ReadIec.wrapper frame
        let doc = XDocument.Parse(xml parsed)
        Assert.Single(doc.Descendants(XName.Get kind)) |> ignore
        let flags = doc.Descendants(XName.Get "ConformanceBit") |> Seq.toArray
        Assert.Equal(24,flags.Length)
        Assert.Equal<string>(bits,flags |> Array.filter (fun x -> x.Attribute(XName.Get "Enabled").Value="true") |> Array.map (fun x -> x.Attribute(XName.Get "Name").Value))
        let fields = Analysis.copyFields parsed.Result
        for value in ["正常释放";"DLMS 版本";"最大 PDU";maximum;"分块读取";"选择性访问"] do Assert.Contains(value,fields)
        Assert.DoesNotContain("详见 XML",fields)
    let wrong = single ReadIec.wrapper (release.Replace("040E01","040E08"))
    Assert.Equal(ParseStatus.Error,wrong.Result.Status)

[<Fact>]
let IecFieldTable () =
    let openFrame = single ReadIec.wrapper "00010001000100386036A1090607608574050801018A0207808B0760857405080201AC0A80083132333435363738BE10040E01000000065F1F0400007E1F04B0"
    let rows = Analysis.copyFields openFrame.Result
    for text in ["逻辑名引用";"ACSE";"LLS";"专用密钥";"认证口令";"••••";"分块执行方法";"1200"] do Assert.Contains(text,rows)
    for secret in ["12345678";"3132333435363738";"31 32 33 34 35 36 37 38"] do
        Assert.DoesNotContain(secret,rows+ (xml openFrame))
    let set = "000100010001001BC1018500010000603534FF0200090C504541303030353339333533"
    for parser,pack in modes do
        let f = single parser (pack set[16..])
        let fields = Analysis.copyFields f.Result
        for text in ["高优先级";"无需确认";"调用标识 5";"数据对象";"0.0.96.53.52.255";"属性编号";"选择性访问";"ASCII";"PEA000539353"] do
            Assert.Contains(text,fields)
        Assert.Contains("PEA000539353",xml f)
        let source = f.Result.Fields |> List.find (fun r -> r.Name="逻辑名（OBIS）")
        Assert.Equal("00 00 60 35 34 FF",source.Data)
        Assert.Equal(6,source.Length)
        let get = single parser (pack getB)
        Assert.Contains("确认服务",Analysis.copyFields get.Result)
        let linkFields = Analysis.copyFields (single ReadIec.hdlc (link getB)).Result
        for text in ["发送序号";"接收序号";"分段标志"] do Assert.Contains(text,linkFields)

[<Fact>]
let SimpleValues () =
    let decode value = single ReadIec.wrapper (wrapReply ("C401C100"+value))
    for value,text in ["05FFFFFF88","-120";"06000004D2","1234";"173FC00000","1.5"
                       "090C07EA0C10030D0A0000800000","2026-12-16 13:10:00"
                       "1907EA0C10030D0A0019800000","2026-12-16 13:10:00.25"
                       "1A07EA0C1003","2026-12-16";"1B0D0A0000","13:10:00"
                       "0409A580","101001011";"09064142263C3E43","AB&<>C"] do
        let parsed = decode value
        Assert.Contains(text,Analysis.copyFields parsed.Result)
        let doc = XDocument.Parse(xml parsed)
        Assert.Contains(text,doc.Root.Value+String.concat "" (doc.Descendants() |> Seq.collect _.Attributes() |> Seq.map _.Value))
    let binary = decode "09040001FF88"
    Assert.DoesNotContain("ASCII",xml binary)
    let invalid = decode "1A07EA023103"
    Assert.Equal(ParseStatus.Error,invalid.Result.Status)

[<Fact>]
let LinkNegotiationAndMaskedParameters () =
    let snrm = MeterInterop.hdlc 0x93 "818012050180060180070400000001080400000001" |> Convert.ToHexString
    let info = Analysis.copyFields (single ReadIec.hdlc snrm).Result
    for item in ["发送信息域上限";"接收信息域上限";"128 字节";"发送窗口";"接收窗口"] do Assert.Contains(item,info)
    let key = "AABBCCDDEEFF00112233445566778899"
    let request = wrap ("602EA109060760857405080101BE21041F010110"+key+"0000065F1F0400007E1F04B0")
    let f = single ReadIec.wrapper request
    Assert.True(f.Result.Sensitive)
    let all = xml f + Analysis.copyFields f.Result
    Assert.Contains("专用密钥",all)
    Assert.DoesNotContain(key,all)
    Assert.DoesNotContain("AA BB CC DD",all)
    let protectedRelease = "6228800100"+secureOpen[50..]
    let trace = wrap secureOpen + wrap protectedRelease
    let frames = (Analysis.run ReadIec.wrapper testKeys CancellationToken.None trace).Frames
    Assert.Contains("InitiateRequest",xml frames[1])
    let releaseReply = "6328800100"+secureAccept[74..]
    let both = wrap secureOpen+wrapReply secureAccept+wrap protectedRelease+wrapReply releaseReply
    let closed = (Analysis.run ReadIec.wrapper testKeys CancellationToken.None (both+wrapReply secureReply)).Frames
    Assert.Contains("InitiateResponse",xml closed[3])
    Assert.DoesNotContain("Decrypted",closed[4].Result.Xml.Value)
