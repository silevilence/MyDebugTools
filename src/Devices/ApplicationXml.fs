namespace MyDebugTools.Devices.Analysis

open System
open System.Xml.Linq
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open MyDebugTools.Devices.Meter.Wire

module internal ApplicationXml =
    let node name = XElement(XName.Get name)
    let attr (x:XElement) name (v:obj) = x.SetAttributeValue(XName.Get name,v)
    let span (x:XElement) pos size =
        if pos>=0 && size>0 then
            attr x "Offset" pos
            attr x "Length" size
        x
    let child (parent:XElement) name pos size (v:obj) =
        let x = span (node name) pos size
        x.SetValue v
        parent.Add x
        x
    let field parent name pos size value = child parent name pos size value |> ignore
    let check ok reason = if not ok then invalidOp reason
    let require (data:byte[]) pos size =
        check (pos>=0 && pos<=data.Length-size) $"偏移 {pos} 需要 {size} 字节，剩余 {max 0 (data.Length-pos)}"
    let exact (data:byte[]) finish =
        check (data.Length=finish) $"应用层期望 {finish} 字节，实收 {data.Length}"
    let hexByte (value:byte) = value.ToString("X2")

    let rec value depth (parent:XElement) offset (data:byte[]) pos =
        check (depth<48) "嵌套层数过多"
        require data pos 1
        let scalar name width decode =
            require data (pos+1) width
            let b = data[pos+1..pos+width]
            let x = child parent name (offset+pos) (width+1) (decode b)
            attr x "Raw" (Convert.ToHexString b)
            pos+1+width
        let i32 (b:byte[]) = Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(b,0))
        let i64 (b:byte[]) = Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt64(b,0))
        match data[pos] with
        | 0uy -> scalar "Null" 0 (fun _ -> "")
        | 1uy | 2uy ->
            let n,start = AttributeRequest.length data (pos+1)
            let x = node (if data[pos]=1uy then "Array" else "Structure")
            attr x "Count" n
            let mutable next = start
            for _ in 1..n do next <- value (depth+1) x offset data next
            parent.Add(span x (offset+pos) (next-pos))
            next
        | 3uy -> scalar "Boolean" 1 (fun b -> b[0]<>0uy)
        | 5uy -> scalar "Int32" 4 (fun b -> i32 b)
        | 6uy -> scalar "UInt32" 4 (fun b -> uint32(i32 b))
        | 9uy | 10uy | 12uy ->
            let n,start = AttributeRequest.length data (pos+1)
            require data start n
            let b = data[start..start+n-1]
            let raw = Convert.ToHexString b
            let name,text =
                match data[pos] with
                | 9uy -> "OctetString",raw
                | 10uy -> "VisibleString",Text.Encoding.ASCII.GetString b
                | _ -> "Utf8String",Text.Encoding.UTF8.GetString b
            let x = child parent name (offset+pos) (start+n-pos) (Xml.XmlConvert.VerifyXmlChars text)
            attr x "Raw" raw
            start+n
        | 15uy -> scalar "Int8" 1 (fun b -> sbyte b[0])
        | 16uy -> scalar "Int16" 2 (fun b -> int16 (u16 b 0))
        | 17uy -> scalar "UInt8" 1 (fun b -> b[0])
        | 18uy -> scalar "UInt16" 2 (fun b -> u16 b 0)
        | 20uy -> scalar "Int64" 8 (fun b -> i64 b)
        | 21uy -> scalar "UInt64" 8 (fun b -> uint64(i64 b))
        | 22uy -> scalar "Enum" 1 (fun b -> b[0])
        | 23uy -> scalar "Float32" 4 (fun b -> BitConverter.Int32BitsToSingle(i32 b))
        | 24uy -> scalar "Float64" 8 (fun b -> BitConverter.Int64BitsToDouble(i64 b))
        | tag -> invalidOp $"偏移 {pos} 未知数据类型 {tag:X2}"

    let result parent offset (data:byte[]) pos =
        match data[pos] with
        | 0uy -> value 0 parent offset data (pos+1)
        | 1uy ->
            field parent "DataAccessError" (offset+pos+1) 1 data[pos+1]
            pos+2
        | _ -> invalidOp "无效数据访问结果"

    let descriptor (parent:XElement) offset (data:byte[]) pos (a:AttributeRequest.Attribute) =
        let x = span (node "Object") (offset+pos) 9
        field x "ClassId" (offset+pos) 2 a.Class
        let ln = child x "LogicalName" (offset+pos+2) 6 a.Name
        attr ln "Raw" (Convert.ToHexString data[pos+2..pos+7])
        attr ln "OBIS" a.Name
        field x "AttributeId" (offset+pos+8) 1 a.Index
        parent.Add x

    let protectedTags = [0x21uy;0x28uy;0xC8uy;0xC9uy;0xCBuy;0xCCuy;0xCDuy;0xCFuy]

    let suiteOptions =
        [{OptionKey="title";Label="系统标题（发送方）";Secret=false}
         {OptionKey="block";Label="全局加密密钥";Secret=true}
         {OptionKey="auth";Label="认证密钥";Secret=true}]

    let protection options decode parent offset (packet:byte[]) =
        let body = Gcm.envelope packet
        let pos = offset+packet.Length-body.Length
        field parent "SecurityControl" pos 1 (hexByte body[0])
        field parent "InvocationCounter" (pos+1) 4 (Gcm.count body)
        if body[0]<>0x30uy then
            attr parent "Incomplete" "不支持的安全控制，无法验证内容"
            field parent "ProtectedBytes" (pos+5) (body.Length-5) (Convert.ToHexString body[5..])
        else
            check (body.Length>=18) "Suite 0 密文或认证标签不完整"
            field parent "Ciphertext" (pos+5) (body.Length-17) (Convert.ToHexString body[5..body.Length-13])
            field parent "AuthenticationTag" (pos+body.Length-12) 12 (Convert.ToHexString body[body.Length-12..])
            let parameters =
                suiteOptions |> List.map (fun spec ->
                    let n = if spec.OptionKey="title" then 8 else 16
                    let text = Map.tryFind spec.OptionKey options |> Option.defaultValue "" |> _.Trim()
                    if text="" then Error ("缺少"+spec.Label)
                    elif not (Access.validHex n text) then Error $"{spec.Label} 需要 {n*2} 位十六进制数"
                    else Ok(hex text))
            match parameters with
            | [Ok title;Ok key;Ok auth] ->
                try
                    let _,plain = Gcm.openPacket title key auth packet
                    let content = span (node "Decrypted") (pos+5) (body.Length-17)
                    attr content "Source" "密文 · 认证标签校验通过"
                    if packet[0]=0x21uy || packet[0]=0x28uy then
                        field content (if plain[0]=1uy then "InitiateRequest" else "InitiateResponse") -1 0 (Convert.ToHexString plain)
                    else content.Add(decode plain : XElement)
                    parent.Add content
                with
                | :? Security.Cryptography.AuthenticationTagMismatchException ->
                    attr parent "Failure" "完整性校验失败，请核对发送方系统标题、密钥和认证标签"
                | _ -> attr parent "Failure" "保护报文服务类型或内层格式错误"
            | _ ->
                let errors = parameters |> List.choose (function Error msg -> Some msg | _ -> None)
                attr parent "Incomplete" ("Suite 0 认证标签未验证 · "+String.concat "，" errors)

    let association options parent offset (data:byte[]) =
        let outer = fields data
        check (outer.Count=1) "关联长度错误"
        let bytes = outer[data[0]]
        let args = fields bytes
        if data[0]<=0x61uy then
            check (args.ContainsKey 0xA1uy) "缺少应用上下文"
            let context = args[0xA1uy]
            check (context.Length=9 && context[..7]=hex "0607608574050801") "应用上下文标识无效"
            if data[0]=0x60uy then check (args.ContainsKey 0xBEuy) "缺少关联协商数据"
            else check (args.ContainsKey 0xA2uy && args.ContainsKey 0xA3uy) "关联结果或诊断缺失"
        let mechanism =
            match Map.tryFind 0x8Buy args |> Option.orElseWith (fun () -> Map.tryFind 0x89uy args) with
            | None when args.ContainsKey 0xACuy -> "未知"
            | None -> "未声明"
            | Some b when b.Length=7 && b[..5]=hex "608574050802" ->
                match b[6] with
                | 0uy -> "无需认证"
                | 1uy -> "LLS"
                | 2uy -> "HLS-AES"
                | 5uy -> "HLS-GMAC"
                | 6uy -> "HLS-SHA256"
                | _ -> "未知"
            | _ -> "未知"
        if data[0]<=0x61uy then attr parent "Login" mechanism
        if mechanism="未知" then attr parent "Incomplete" "未知认证机制"
        let mutable i = 0
        while i<bytes.Length do
            let tag = bytes[i]
            let b = args[tag]
            let _,start = AttributeRequest.length bytes (i+1)
            let name =
                match tag with
                | 0xA1uy -> "ApplicationContext"
                | 0xA2uy -> "AssociationResult"
                | 0xA3uy -> "Diagnostic"
                | 0xBEuy -> "UserInformation"
                | 0xA4uy -> "ResponderTitle"
                | 0xA6uy -> "CallerTitle"
                | 0x89uy | 0x8Buy -> "Mechanism"
                | 0xAAuy -> "ServerChallenge"
                | 0x80uy -> "Reason"
                | 0xACuy -> "Authentication"
                | _ -> "Tag"+hexByte tag
            let pos = offset+data.Length-bytes.Length+i
            let size = start-i+b.Length
            if tag=0xACuy then
                let challenge = mechanism.StartsWith("HLS")
                let v = if challenge then Convert.ToHexString ((fields b)[0x80uy]) else "••••"
                field parent (if challenge then "ClientChallenge" else name) pos size v
            elif tag=0xA2uy && data[0]=0x61uy then
                let code = (fields b)[2uy] |> Array.exactlyOne
                let status = if code=0uy then "接受关联，双向认证状态未确定" else "拒绝关联"
                attr (child parent name pos size code) "Meaning" status
            elif tag=0xBEuy then
                let payload = (fields b)[4uy]
                let inner = span (node name) pos size
                if List.contains payload[0] protectedTags then
                    check (payload[0]=0x21uy || payload[0]=0x28uy) "未知的受保护协商数据"
                    protection options (fun _ -> invalidOp "协商数据无效") inner (pos+size-payload.Length) payload
                else
                    check (payload.Length>=14 && payload[0]=(if data[0]=0x60uy then 1uy else 8uy)) "协商数据不完整"
                    inner.SetValue(Convert.ToHexString payload)
                parent.Add inner
            else field parent name pos size (Convert.ToHexString b)
            i <- start+b.Length

    let outcome parent offset (data:byte[]) pos =
        let code = data[pos]
        let meaning =
            match code with
            | 0uy -> "成功"
            | 3uy -> "拒绝访问"
            | 4uy -> "对象或方法不存在"
            | 12uy -> "参数类型或格式错误"
            | 19uy -> "块号错误"
            | _ -> "服务错误"
        attr (child parent "Result" (offset+pos) 1 code) "Meaning" meaning

    let explainValue parent offset (data:byte[]) pos (a:AttributeRequest.Attribute) =
        let finish = value 0 parent offset data pos
        if a.Index=2 then
            let encoded = data[pos..finish-1]
            let mapping = Obis.common |> Array.tryFind (fun m -> m.Ln=a.Name && m.Class=a.Class)
            match mapping with
            | Some m when m.Class=8 ->
                let dt = MeterClock.decode encoded
                field parent "DateTime" (offset+pos) encoded.Length (dt.ToString("yyyy-MM-dd HH:mm:ss"))
            | Some m when m.Class=3 && (data[pos]=5uy || data[pos]=6uy) ->
                let decoded = Cosem.decode m encoded
                let derived = child parent "DerivedValue" (offset+pos) encoded.Length decoded
                attr derived "Source" ("0012 · "+m.Label)
            | _ -> ()
        finish

    let action parent offset (data:byte[]) =
        require data 3 10
        let cls,ln,methodId = u16 data 3,Cosem.ln data[5..10],int data[11]
        field parent "ClassId" (offset+3) 2 cls
        let name = child parent "LogicalName" (offset+5) 6 ln
        attr name "OBIS" ln
        let methodNode = child parent "MethodId" (offset+11) 1 methodId
        if cls=15 && ln=Obis.directory && methodId=1 then attr methodNode "Meaning" "HLS 挑战应答，未验证身份"
        if (cls=3 && methodId=1) || (cls=8 && methodId=6) then
            attr methodNode "Meaning" (Obis.standard cls ln methodId).Label
        match data[12] with
        | 0uy -> exact data 13
        | 1uy -> exact data (value 0 parent offset data 13)
        | _ -> invalidOp "方法参数标志错误"
        $"{cls}/{ln}/{methodId}",(cls=15 && ln=Obis.directory && methodId=1)

    let setValues x offset (data:byte[]) pos (items:AttributeRequest.Attribute[]) listed =
        let count,start = if listed then AttributeRequest.length data pos else 1,pos
        check (count=items.Length) "写入值和目标数量不一致"
        let mutable next = start
        for a in items do next <- explainValue x offset data next a
        exact data next

    let services =
        Map.ofList [0x60uy,"AARQ";0x61uy,"AARE";0x62uy,"RLRQ";0x63uy,"RLRE"
                    0xC1uy,"SetRequest";0xC5uy,"SetResponse";0xC3uy,"ActionRequest";0xC7uy,"ActionResponse"
                    0xC0uy,"GetRequest";0xC4uy,"GetResponse";0xD8uy,"ExceptionResponse"]

    type Exchange = int*int*byte*byte
    type Request = { Number:int; Target:string; Listed:bool; Authentication:bool }
    let readResults parent offset data listed pos =
        let count,start = if listed then AttributeRequest.length data pos else 1,pos
        check (count>0) "GET 结果列表为空"
        let mutable next = start
        for _ in 1..count do next <- result parent offset data next
        exact data next

    type Conversation(options) =
        let mutable pending = Map.empty<Exchange,Request option>
        let mutable blocks = Map.empty<Exchange,ResizeArray<int[]*byte[]>>
        let mutable writeTargets = Map.empty<Exchange,AttributeRequest.Attribute[]*bool>
        member _.Reset() =
            writeTargets <- Map.empty
            pending <- Map.empty
            blocks <- Map.empty
        member private _.ReadBlock (x:XElement) (sources:int[]) src dst offset (data:byte[]) pos =
            let id = src,dst,data[0],data[2]
            let final,n = AttributeRequest.blockHeader data pos
            let get = data[0]=0xC4uy
            field x "LastBlock" (offset+pos) 1 final
            field x "BlockNumber" (offset+pos+1) 4 n
            if get && data[8]=1uy then
                blocks <- blocks.Remove id
                exact data 10
                field x "DataAccessError" (offset+9) 1 data[9]
            else
                if get then check (data[8]=0uy) "分块选择无效"
                let count,start = AttributeRequest.length data (if get then 9 else pos+5)
                exact data (start+count)
                let part = data[start..]
                field x "RawBlock" (offset+start) count (Convert.ToHexString part)
                let parts = Map.tryFind id blocks |> Option.defaultWith ResizeArray
                if n<>parts.Count+1 || count=0 || (get && Map.tryFind (dst,src,0xC0uy,data[2]) pending=Some None) ||
                   (not get && not (writeTargets.ContainsKey id)) then
                    blocks <- blocks.Remove id
                    attr x "Incomplete" "缺块、重复、乱序或调用不明确"
                else
                    parts.Add(sources,part)
                    if not final then
                        blocks <- blocks.Add(id,parts)
                        attr x "Incomplete" "等待后续应用块"
                    else
                        blocks <- blocks.Remove id
                        let full = parts |> Seq.map snd |> Array.concat
                        let assembled = node "Reassembled"
                        attr assembled "Layer" "DLMS"
                        attr assembled "Service" (if get then "GET" else "SET")
                        attr assembled "InvokeIdAndPriority" (hexByte data[2])
                        attr assembled "SourceFrames" (parts |> Seq.collect fst |> Seq.map string |> String.concat ",")
                        if get then
                            let key = dst,src,0xC0uy,data[2]
                            let request = Map.tryFind key pending |> Option.flatten
                            for r in Option.toList request do
                                attr assembled "SourceFrame" r.Number
                                attr assembled "Target" r.Target
                            if request |> Option.exists _.Listed then readResults assembled Int32.MinValue full true 0
                            else exact full (value 0 assembled Int32.MinValue full 0)
                            pending <- pending.Remove key
                        else
                            let items,listed = writeTargets[id]
                            writeTargets <- writeTargets.Remove id
                            if items.Length=0 then
                                let targets,finish = AttributeRequest.descriptors true full 0
                                for i,a in Array.indexed targets do descriptor assembled Int32.MinValue full (finish-(targets.Length-i)*10) a
                                setValues assembled Int32.MinValue full finish targets true
                            else setValues assembled Int32.MinValue full 0 items listed
                        x.Add assembled
        member this.Decode (sources:int[]) src dst offset (data:byte[]) =
            let number = Array.last sources
            let tag = data[0]
            let name = services |> Map.tryFind tag |> Option.defaultValue "Unknown"
            let kind =
                if tag=0xC0uy || tag=0xC4uy then
                    match data[1] with
                    | 1uy -> name+"Normal"
                    | 2uy -> if tag=0xC0uy then "GetRequestNext" else "GetResponseWithDataBlock"
                    | 3uy -> name+"WithList"
                    | _ -> invalidOp $"未知 {name} 类型"
                elif tag=0xC1uy || tag=0xC5uy || tag=0xC3uy || tag=0xC7uy then
                    match data[1] with
                    | 1uy -> name+"Normal"
                    | 2uy | 3uy when tag=0xC1uy || tag=0xC5uy -> name+"Block"+string data[1]
                    | 4uy | 5uy when tag=0xC1uy || tag=0xC5uy -> name+"List"+string data[1]
                    | _ -> invalidOp $"未知 {name} 类型"
                elif List.contains tag protectedTags then "Protected"
                else name
            let x = span (node kind) offset data.Length
            let direction =
                if kind="Protected" then
                    if tag=0x28uy || tag>=0xCCuy then "服务端应答" else "客户端请求"
                elif name.Contains "Response" || name="AARE" || name="RLRE" then "服务端应答"
                elif name="Unknown" then "方向未知" else "客户端请求"
            match tag with
            | t when List.contains t protectedTags ->
                attr x "ServiceTag" (hexByte t)
                protection options (fun plain -> this.Decode sources src dst Int32.MinValue plain |> fst) x offset data
            | 0x60uy | 0x61uy | 0x62uy | 0x63uy ->
                this.Reset()
                association options x offset data
            | 0xD8uy ->
                exact data 3
                field x "StateError" (offset+1) 1 data[1]
                field x "ServiceError" (offset+2) 1 data[2]
            | 0xC0uy | 0xC4uy | 0xC1uy | 0xC5uy | 0xC3uy | 0xC7uy ->
                let invoke = data[2]
                field x "InvokeIdAndPriority" (offset+2) 1 (hexByte invoke)
                let key = src,dst,tag,invoke
                let listed = if tag=0xC1uy || tag=0xC5uy then data[1]>=4uy else data[1]=3uy
                let remember (target,authentication) =
                    let r = {Number=number;Target=target;Listed=listed;Authentication=authentication}
                    pending <- Map.add key (if pending.ContainsKey key then None else Some r) pending
                let pair () =
                    let request = dst,src,tag-4uy,invoke
                    match Map.tryFind request pending with
                    | Some(Some r) when r.Listed=listed ->
                        attr x "SourceFrame" r.Number
                        attr x "Target" r.Target
                        if r.Authentication then attr x "Meaning" "HLS 应答，未验证身份"
                    | _ -> ()
                    pending <- Map.remove request pending
                if tag=0xC3uy then
                    remember (action x offset data)
                elif tag=0xC7uy then
                    outcome x offset data 3
                    match data[4] with
                    | 0uy -> exact data 5
                    | 1uy -> exact data (result x offset data 5)
                    | _ -> invalidOp "方法返回参数标志错误"
                    pair()
                elif tag=0xC5uy then
                    let count,start = if listed then AttributeRequest.length data 3 else (if data[1]=2uy then 0 else 1),3
                    for i in start..start+count-1 do outcome x offset data i
                    let next = start+count
                    if data[1]>=2uy && data[1]<=4uy then
                        exact data (next+4)
                        field x "BlockNumber" (offset+next) 4 (Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,next)))
                    else exact data next
                    if data[1]<>2uy then pair()
                elif tag=0xC1uy && (data[1]=3uy || AttributeRequest.embeddedList data) then
                    if data[1]=4uy && data[4..7]=intBytes 1 then writeTargets <- writeTargets.Add(key,([||],true))
                    this.ReadBlock x sources src dst offset data 3
                elif tag<>0xC1uy && data[1]=2uy then
                    if tag=0xC0uy then
                        exact data 7
                        field x "BlockNumber" (offset+3) 4 (Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,3)))
                    else this.ReadBlock x sources src dst offset data 3
                elif tag=0xC0uy || tag=0xC1uy then
                    if tag=0xC0uy then blocks <- blocks.Remove((dst,src,0xC4uy,invoke))
                    let items,finish = AttributeRequest.descriptors listed data 3
                    for i,a in Array.indexed items do descriptor x offset data (finish-(items.Length-i)*10) a
                    let target = items |> Array.map (fun a -> $"{a.Class}/{a.Name}/{a.Index}") |> String.concat ", "
                    if tag=0xC0uy then exact data finish
                    elif data[1]=2uy || data[1]=5uy then
                        writeTargets <- writeTargets.Add(key,(items,listed))
                        this.ReadBlock x sources src dst offset data finish
                    else
                        blocks <- blocks.Remove key
                        writeTargets <- writeTargets.Remove key
                        setValues x offset data finish items listed
                    remember (target,false)
                else
                    blocks <- blocks.Remove key
                    readResults x offset data listed 3
                    pair()
            | _ -> attr x "Raw" (Convert.ToHexString data)
            x,direction

    type Document(name,raw:byte[]) =
        let root = node name
        let rows = ResizeArray<ParsedField>()
        let errors = ResizeArray<ParseProblem>()
        let mutable status = ParseStatus.Success
        let mutable sensitive = false
        let mutable direction = "方向未知"
        let mutable summary = name
        member _.Root = root
        member _.Sensitive with get() = sensitive and set v = sensitive <- v
        member _.Summary with set v = summary <- v
        member _.Direction with set v = direction <- v
        member _.Field title tag pos size (v:obj) =
            let text = Analysis.hex raw[pos..pos+size-1]
            let el = child root tag pos size v
            attr el "Raw" text
            rows.Add {Name=title;Start=pos;Length=size;Data=text;Note=string v}
        member _.Issue state pos length reason =
            if status<>ParseStatus.Error then status <- state
            errors.Add {At=pos;Count=length;Message=reason}
            field root "Diagnostic" pos length reason
        member private this.Check (app:XElement) pos length =
            for e in app.DescendantsAndSelf() do
                for name,state in ["Incomplete",ParseStatus.Partial;"Failure",ParseStatus.Error] do
                    let diagnostic = e.Attribute(XName.Get name)
                    if not (isNull diagnostic) then this.Issue state pos length diagnostic.Value
        member this.Application (conversation:Conversation) number src dst pos (data:byte[]) =
            sensitive <- data.Length>0 && data[0]=0x60uy
            let payload = span (node "Payload") pos data.Length
            root.Add payload
            let text = if sensitive then "••••" else Analysis.hex data
            rows.Add {Name=(if name="Wrapper" then "载荷" else "信息域");Start=pos;Length=data.Length;Data=text;Note="应用层报文 · 详见 XML"}
            try
                let app,dir = conversation.Decode [|number|] src dst pos data
                direction <- dir
                summary <- app.Name.LocalName
                payload.Add app
                this.Check app pos data.Length
                if summary="Unknown" then this.Issue ParseStatus.Partial pos data.Length $"未知应用服务 {data[0]:X2}"
            with ex ->
                conversation.Reset()
                let reason =
                    match ex with
                    | :? InvalidOperationException -> ex.Message
                    | _ -> "应用层字段缺失、类型或长度错误"
                summary <- "载荷损坏"
                this.Issue ParseStatus.Error pos data.Length reason
                if not sensitive then attr payload "Raw" (Convert.ToHexString data)
        member this.Assembled (conversation:Conversation) src dst pos length sources data =
            try
                let app,dir = conversation.Decode sources src dst Int32.MinValue data
                let assembled = node "Reassembled"
                attr assembled "Layer" "HDLC"
                attr assembled "Service" app.Name.LocalName
                attr assembled "SourceFrames" (String.Join(",",sources))
                assembled.Add app
                root.Add assembled
                direction <- dir
                summary <- "链路重组 · "+app.Name.LocalName
                this.Check app pos length
                if app.Name.LocalName="Unknown" then this.Issue ParseStatus.Partial pos length "重组后服务未知"
            with _ ->
                conversation.Reset()
                this.Issue ParseStatus.Partial pos length "重组后载荷不完整"
        member _.Finish() =
            attr root "Status" (string status)
            ParseStep.Frame {Length=raw.Length;Status=status;Direction=direction;Summary=summary;Fields=List.ofSeq rows
                             Xml=Some(root.ToString());Problems=List.ofSeq errors;Sensitive=sensitive}
