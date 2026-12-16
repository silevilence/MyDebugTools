namespace MyDebugTools.Devices.Analysis

open System
open System.Xml.Linq
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open MyDebugTools.Devices.Meter.Wire

module internal ApplicationXml =
    open IecData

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
        | 4uy ->
            let n,start = AttributeRequest.length data (pos+1)
            let size = (n+7)/8
            require data start size
            let bits = String(Array.init n (fun i -> if int data[start+i/8] &&& (128 >>> (i%8))=0 then '0' else '1'))
            let x = child parent "BitString" (offset+pos) (start+size-pos) bits
            attr x "Count" n
            attr x "Raw" (Convert.ToHexString data[start..start+size-1])
            start+size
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
            if data[pos]=9uy then octetMeaning b |> Option.iter (meaning x)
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
        | 25uy -> scalar "DateTime" 12 (calendar 25uy)
        | 26uy -> scalar "Date" 5 (calendar 26uy)
        | 27uy -> scalar "Time" 4 (calendar 27uy)
        | tag -> invalidOp $"偏移 {pos} 未知数据类型 {tag:X2}"

    let result parent offset (data:byte[]) pos =
        field parent "ResultChoice" (offset+pos) 1 (if data[pos]=0uy then "数据" else "访问错误")
        match data[pos] with
        | 0uy -> value 0 parent offset data (pos+1)
        | 1uy ->
            field parent "DataAccessError" (offset+pos+1) 1 data[pos+1]
            pos+2
        | _ -> invalidOp "无效数据访问结果"

    let classField x pos cls =
        let label =
            match cls with
            | 1 -> "数据对象（Data）" | 3 -> "寄存器" | 4 -> "扩展寄存器"
            | 5 -> "需量寄存器" | 7 -> "曲线记录" | 8 -> "时钟"
            | 12 -> "短名关联" | 15 -> "逻辑名关联" | 64 -> "安全设置"
            | _ -> "接口类"
        meaning (child x "ClassId" pos 2 cls) label

    let descriptor (parent:XElement) offset (data:byte[]) pos (a:AttributeRequest.Attribute) =
        let x = span (node "Object") (offset+pos) 10
        classField x (offset+pos) a.Class
        let ln = child x "LogicalName" (offset+pos+2) 6 a.Name
        attr ln "Raw" (Convert.ToHexString data[pos+2..pos+7])
        attr ln "OBIS" a.Name
        let id = child x "AttributeId" (offset+pos+8) 1 a.Index
        match a.Class,a.Index with
        | _,1 -> meaning id "逻辑名"
        | (1|3|4),2 -> meaning id "值（Value）"
        | 8,2 -> meaning id "当前日期时间"
        | (3|4),3 -> meaning id "倍率与单位"
        | _ -> ()
        field x "AccessSelection" (offset+pos+9) 1 false
        parent.Add x

    let protectedTags = [0x21uy;0x28uy;0xC8uy;0xC9uy;0xCBuy;0xCCuy;0xCDuy;0xCFuy]

    let suiteOptions =
        [{OptionKey="title";Label="系统标题（发送方）";Secret=false}
         {OptionKey="block";Label="全局加密密钥";Secret=true}
         {OptionKey="auth";Label="认证密钥";Secret=true}]

    type SenderTitle = { Hex:string; Source:string }
    type AssociationTitles =
        | Opening of caller:SenderTitle option
        | Established of caller:SenderTitle option * responder:SenderTitle option
        | Closing of responder:SenderTitle option

    let protectedResponse tag = tag=0x28uy || tag>=0xCCuy

    let protection options inferred decode parent offset (packet:byte[]) =
        let body = Gcm.envelope packet
        let pos = offset+packet.Length-body.Length
        let control = child parent "SecurityControl" pos 1 (hexByte body[0])
        let mode =
            match body[0] &&& 0x30uy with
            | 0x30uy -> "认证与加密" | 0x20uy -> "仅加密" | 0x10uy -> "仅认证" | _ -> "无保护"
        let suite = body[0] &&& 15uy
        meaning control $"Suite {suite} · {mode}"
        field parent "InvocationCounter" (pos+1) 4 (Gcm.count body)
        if body[0]<>0x30uy then
            attr parent "Incomplete" "不支持的安全控制，无法验证内容"
            field parent "ProtectedBytes" (pos+5) (body.Length-5) (Convert.ToHexString body[5..])
        else
            check (body.Length>=18) "Suite 0 密文或认证标签不完整"
            field parent "Ciphertext" (pos+5) (body.Length-17) (Convert.ToHexString body[5..body.Length-13])
            field parent "AuthenticationTag" (pos+body.Length-12) 12 (Convert.ToHexString body[body.Length-12..])
            let manual = Map.tryFind "title" options |> Option.defaultValue "" |> _.Trim()
            let options =
                match inferred with
                | _ when manual<>"" ->
                    attr parent "SystemTitleSource" "手动填写"
                    options
                | Some title ->
                    attr parent "SystemTitleSource" title.Source
                    attr parent "SystemTitle" title.Hex
                    Map.add "title" title.Hex options
                | None -> options
            let parameters =
                suiteOptions |> List.map (fun spec ->
                    let n = if spec.OptionKey="title" then 8 else 16
                    let text = Map.tryFind spec.OptionKey options |> Option.defaultValue "" |> _.Trim()
                    if text="" && spec.OptionKey="title" then
                        let handshake = if protectedResponse packet[0] then "AARE" else "AARQ"
                        Error $"缺少发送方系统标题，请一并粘贴 {handshake} 或手动填写"
                    elif text="" then Error ("缺少"+spec.Label)
                    elif not (Access.validHex n text) then Error $"{spec.Label} 需要 {n*2} 位十六进制数"
                    else Ok(hex text))
            match parameters with
            | [Ok title;Ok key;Ok auth] ->
                try
                    let _,plain = Gcm.openPacket title key auth packet
                    let content = span (node "Decrypted") (pos+5) (body.Length-17)
                    attr content "Source" "密文 · 认证标签校验通过"
                    if packet[0]=0x21uy || packet[0]=0x28uy then
                        initiate content Int32.MinValue (packet[0]=0x21uy) plain
                    else content.Add(decode plain : XElement)
                    parent.Add content
                with
                | :? Security.Cryptography.AuthenticationTagMismatchException ->
                    attr parent "Failure" "完整性校验失败，请核对发送方系统标题、密钥和认证标签"
                | _ -> attr parent "Failure" "保护报文服务类型或内层格式错误"
            | _ ->
                let errors = parameters |> List.choose (function Error msg -> Some msg | _ -> None)
                attr parent "Incomplete" ("Suite 0 认证标签未验证 · "+String.concat "，" errors)

    let association options number releaseTitle parent offset (data:byte[]) =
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
        // The ACSE title wraps an eight-byte OCTET STRING, not the tag and length.
        let title =
            let read tag name =
                Map.tryFind tag args |> Option.bind (fun encoded ->
                    let inner = fields encoded
                    match Map.tryFind 4uy inner with
                    | Some value when inner.Count=1 && value.Length=8 ->
                        Some {Hex=Convert.ToHexString value;Source= $"{name} · 帧 {number}"}
                    | _ ->
                        attr parent "Incomplete" $"{name} 系统标题应为 8 字节"
                        None)
            match data[0] with
            | 0x60uy -> read 0xA6uy "AARQ"
            | 0x61uy -> read 0xA4uy "AARE"
            | _ -> releaseTitle
        let mutable accepted = true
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
                | 0x8Auy -> "SenderRequirements"
                | 0x88uy -> "ResponderRequirements"
                | 0x89uy | 0x8Buy -> "Mechanism"
                | 0xAAuy -> "ServerChallenge"
                | 0x80uy -> "Reason"
                | 0xACuy -> "Authentication"
                | _ -> "Tag"+hexByte tag
            let pos = offset+data.Length-bytes.Length+i
            let size = start-i+b.Length
            if title.IsSome && ((tag=0xA6uy && data[0]=0x60uy) || (tag=0xA4uy && data[0]=0x61uy)) then
                field parent name (pos+size-8) 8 title.Value.Hex
            elif tag=0xA1uy && b.Length=9 then
                let context =
                    match b[8] with
                    | 1uy -> "逻辑名引用（LN）"
                    | 2uy -> "短名引用（SN）"
                    | 3uy -> "逻辑名引用（LN）· 报文保护"
                    | 4uy -> "短名引用（SN）· 报文保护"
                    | _ -> "未知应用上下文"
                meaning (child parent name pos size (Convert.ToHexString b)) context
            elif tag=0x8Auy || tag=0x88uy then
                check (b.Length>=2 && b[0]<8uy) "ACSE 要求位串不完整"
                let auth = b[1] &&& 0x80uy <> 0uy
                meaning (child parent name pos size (Convert.ToHexString b)) (if auth then "认证位 1 · 要求认证" else "认证位 0 · 无需认证")
            elif tag=0x89uy || tag=0x8Buy then
                field parent name pos size mechanism
            elif tag=0xA3uy && data[0]=0x61uy then
                let detail = fields b
                let source,reason =
                    if detail.ContainsKey 0xA1uy then "服务用户",detail[0xA1uy]
                    else "服务提供方",detail[0xA2uy]
                let code = (fields reason)[2uy] |> Array.exactlyOne
                let explanation =
                    match code with
                    | 0uy -> "正常" | 13uy -> "认证失败" | 14uy -> "需要进一步认证"
                    | _ -> "关联诊断"
                meaning (child parent name pos size code) (source+" · "+explanation)
            elif tag=0xACuy then
                let challenge = mechanism.StartsWith("HLS")
                let v = if challenge then Convert.ToHexString ((fields b)[0x80uy]) else "••••"
                field parent (if challenge then "ClientChallenge" else name) pos size v
            elif tag=0xA2uy && data[0]=0x61uy then
                let code = (fields b)[2uy] |> Array.exactlyOne
                accepted <- code=0uy
                let status = if accepted then "接受关联，双向认证状态未确定" else "拒绝关联"
                attr (child parent name pos size code) "Meaning" status
            elif tag=0x80uy && data[0]>=0x62uy then
                let code = Array.exactlyOne b
                let reason =
                    match data[0],code with
                    | _,0uy -> "正常释放"
                    | 0x62uy,1uy -> "紧急释放"
                    | 0x63uy,1uy -> "关联未释放"
                    | _,30uy -> "用户定义"
                    | _ -> "未知原因"
                meaning (child parent name pos size code) reason
            elif tag=0xBEuy then
                let payload = (fields b)[4uy]
                let inner = span (node name) pos size
                field inner "UserInformationHeader" pos (size-payload.Length) payload.Length
                let request = data[0]=0x60uy || data[0]=0x62uy
                if List.contains payload[0] protectedTags then
                    check (payload[0]=(if request then 0x21uy else 0x28uy)) "未知的受保护协商数据"
                    protection options title (fun _ -> invalidOp "协商数据无效") inner (pos+size-payload.Length) payload
                else
                    initiate inner (pos+size-payload.Length) request payload
                parent.Add inner
            else field parent name pos size (Convert.ToHexString b)
            i <- start+b.Length
        title,accepted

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
            | Some m when m.Class=8 && data[pos]=9uy && encoded.Length=14 ->
                let clock = calendar 25uy encoded[2..]
                let octets = (parent:XElement).Elements(XName.Get "OctetString") |> Seq.last
                meaning octets ("电表时钟 · "+clock)
            | Some m when m.Class=3 && (data[pos]=5uy || data[pos]=6uy) ->
                let decoded = Cosem.decode m encoded
                let derived = child parent "DerivedValue" (offset+pos) encoded.Length decoded
                attr derived "Source" ("0012 · "+m.Label)
            | _ -> ()
        finish

    let action parent offset (data:byte[]) =
        require data 3 10
        let cls,ln,methodId = u16 data 3,Cosem.ln data[5..10],int data[11]
        classField parent (offset+3) cls
        let name = child parent "LogicalName" (offset+5) 6 ln
        attr name "OBIS" ln
        let methodNode = child parent "MethodId" (offset+11) 1 methodId
        if cls=15 && ln=Obis.directory && methodId=1 then attr methodNode "Meaning" "HLS 挑战应答，未验证身份"
        if (cls=3 && methodId=1) || (cls=8 && methodId=6) then
            attr methodNode "Meaning" (Obis.standard cls ln methodId).Label
        field parent "ParameterPresent" (offset+12) 1 (data[12]<>0uy)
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
        let mutable titles = Map.empty<int*int,AssociationTitles>
        let clearExchanges () =
            writeTargets <- Map.empty
            pending <- Map.empty
            blocks <- Map.empty
        let sender src dst tag =
            let response = protectedResponse tag
            let endpoints = if response then dst,src else src,dst
            match Map.tryFind endpoints titles with
            | Some (Opening caller) when not response -> caller
            | Some (Established(caller,responder)) -> if response then responder else caller
            | _ -> None
        member _.Reset() =
            clearExchanges()
            titles <- Map.empty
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
                    if protectedResponse tag then "服务端应答" else "客户端请求"
                elif name.Contains "Response" || name="AARE" || name="RLRE" then "服务端应答"
                elif name="Unknown" then "方向未知" else "客户端请求"
            let service =
                match kind with
                | "AARQ" -> "关联请求"
                | "AARE" -> "关联应答"
                | "RLRQ" -> "释放请求"
                | "RLRE" -> "释放应答"
                | "Protected" -> "受保护报文"
                | _ ->
                    match tag with
                    | 0xC0uy -> "读取属性请求" | 0xC4uy -> "读取属性应答"
                    | 0xC1uy -> "写入属性请求" | 0xC5uy -> "写入属性应答"
                    | 0xC3uy -> "方法调用请求" | 0xC7uy -> "方法调用应答"
                    | _ -> direction
            meaning (child x "Service" offset 1 kind) service
            if tag>=0x60uy && tag<=0x63uy then
                let length,start = AttributeRequest.length data 1
                field x "ContentLength" (offset+1) (start-1) length
            match tag with
            | t when List.contains t protectedTags ->
                attr x "ServiceTag" (hexByte t)
                protection options (sender src dst tag) (fun plain -> this.Decode sources src dst Int32.MinValue plain |> fst) x offset data
            | 0x60uy | 0x61uy | 0x62uy | 0x63uy ->
                clearExchanges()
                let endpoints = if tag=0x60uy || tag=0x62uy then src,dst else dst,src
                let previous =
                    match tag with
                    | 0x62uy -> sender src dst 0x21uy
                    | 0x63uy ->
                        match Map.tryFind endpoints titles with
                        | Some (Closing responder) -> responder
                        | _ -> sender src dst 0x28uy
                    | _ -> None
                let title,accepted = association options number previous x offset data
                match tag with
                | 0x60uy -> titles <- titles.Add(endpoints,Opening title)
                | 0x61uy when accepted ->
                    let caller =
                        match Map.tryFind endpoints titles with
                        | Some (Opening request) -> request
                        | _ -> None
                    titles <- titles.Add(endpoints,Established(caller,title))
                | 0x62uy ->
                    // The peer may still send a protected release response, but no business APDU may reuse this association.
                    titles <- titles.Add(endpoints,Closing (sender dst src 0x28uy))
                | _ -> titles <- titles.Remove endpoints
            | 0xD8uy ->
                exact data 3
                field x "StateError" (offset+1) 1 data[1]
                field x "ServiceError" (offset+2) 1 data[2]
            | 0xC0uy | 0xC4uy | 0xC1uy | 0xC5uy | 0xC3uy | 0xC7uy ->
                let invoke = data[2]
                let variant =
                    match tag,data[1] with
                    | _,1uy -> "普通"
                    | 0xC0uy,2uy -> "请求下一块"
                    | 0xC4uy,2uy -> "分块应答"
                    | 0xC1uy,2uy -> "首块写入"
                    | 0xC1uy,3uy -> "后续块写入"
                    | 0xC5uy,2uy -> "分块确认"
                    | 0xC5uy,3uy -> "末块确认"
                    | _ -> "列表"
                field x "Choice" (offset+1) 1 variant
                let call = child x "InvokeIdAndPriority" (offset+2) 1 (hexByte invoke)
                let priority = if invoke &&& 0x80uy<>0uy then "高优先级" else "普通优先级"
                let confirmation = if invoke &&& 0x40uy<>0uy then "确认服务" else "无需确认"
                let id = invoke &&& 15uy
                attr call "Priority" priority
                attr call "ServiceClass" confirmation
                attr call "InvokeId" id
                meaning call $"{priority} · {confirmation} · 调用标识 {id}"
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
            let note =
                match tag with
                | "Version" -> $"Wrapper 协议版本 {v}"
                | "SourcePort" | "DestinationPort" -> $"Wrapper 端口 {v}（协议字段）"
                | "PayloadLength" -> $"声明 {v} 字节，实际 {raw.Length-8} 字节"
                | _ -> string v
            rows.Add {Name=title;Start=pos;Length=size;Data=text;Note=note}
        member _.Segment pos size text =
            field root "Segment" pos size text
            rows.Add {Name="分段数据";Start=pos;Length=size;Data=text;Note="HDLC 信息域"}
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
            try
                let app,dir = conversation.Decode [|number|] src dst pos data
                direction <- dir
                summary <- app.Name.LocalName
                payload.Add app
                if not (Seq.isEmpty (app.Descendants(XName.Get "DedicatedKey"))) then sensitive <- true
                IecFields.append rows raw app
                this.Check app pos data.Length
                if summary="Unknown" then
                    rows.Add {Name="未识别载荷";Start=pos;Length=data.Length;Data=Analysis.hex data;Note="未知服务"}
                    this.Issue ParseStatus.Partial pos data.Length $"未知应用服务 {data[0]:X2}"
            with ex ->
                conversation.Reset()
                let reason =
                    match ex with
                    | :? InvalidOperationException -> ex.Message
                    | _ -> "应用层字段缺失、类型或长度错误"
                summary <- "载荷损坏"
                rows.Add {Name="异常载荷";Start=pos;Length=data.Length;Data=(if sensitive then "••••" else Analysis.hex data);Note=reason}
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
