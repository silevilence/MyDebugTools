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

    let association parent offset (data:byte[]) =
        let outer = fields data
        check (outer.Count=1) "关联长度错误"
        let bytes = outer[data[0]]
        let args = fields bytes
        if data[0]<=0x61uy then check (args.ContainsKey 0xA1uy) "缺少应用上下文"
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
                | 0x80uy -> "Reason"
                | 0xACuy -> "Authentication"
                | _ -> "Tag"+hexByte tag
            let v = if tag=0xACuy then "••••" else Convert.ToHexString b
            field parent name (offset+data.Length-bytes.Length+i) (start-i+b.Length) v
            i <- start+b.Length

    let services =
        Map.ofList [0x60uy,"AARQ";0x61uy,"AARE";0x62uy,"RLRQ";0x63uy,"RLRE"
                    0xC0uy,"GetRequest";0xC4uy,"GetResponse";0xD8uy,"ExceptionResponse"]

    type Conversation() =
        let mutable pending = Map.empty<int*int*byte*byte,(int*string) option>
        let mutable blocks = Map.empty<int*int*byte*byte,ResizeArray<int*byte[]>>
        member _.Reset() =
            pending <- Map.empty
            blocks <- Map.empty
        member private _.ReadBlock (x:XElement) number src dst offset (data:byte[]) =
            let id = src,dst,data[0],data[2]
            require data 3 6
            let n = Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,4))
            let final = data[3]<>0uy
            check (List.contains data[3] [0uy;1uy;255uy]) "结束标志无效"
            field x "LastBlock" (offset+3) 1 final
            field x "BlockNumber" (offset+4) 4 n
            if data[8]=1uy then
                blocks <- blocks.Remove id
                exact data 10
                field x "DataAccessError" (offset+9) 1 data[9]
            else
                check (data[8]=0uy) "分块选择无效"
                let count,start = AttributeRequest.length data 9
                exact data (start+count)
                let part = data[start..]
                field x "RawBlock" (offset+start) count (Convert.ToHexString part)
                let parts = Map.tryFind id blocks |> Option.defaultWith ResizeArray
                if n<>parts.Count+1 || count=0 || Map.tryFind (dst,src,0xC0uy,data[2]) pending=Some None then
                    blocks <- blocks.Remove id
                    attr x "Incomplete" "缺块、重复、乱序或调用不明确"
                else
                    parts.Add(number,part)
                    if not final then
                        blocks <- blocks.Add(id,parts)
                        attr x "Incomplete" "等待后续应用块"
                    else
                        blocks <- blocks.Remove id
                        let full = parts |> Seq.map snd |> Array.concat
                        let assembled = node "Reassembled"
                        attr assembled "SourceFrames" (parts |> Seq.map (fst >> string) |> String.concat ",")
                        exact full (value 0 assembled Int32.MinValue full 0)
                        x.Add assembled
        member this.Decode number src dst offset (data:byte[]) =
            let tag = data[0]
            let name = services |> Map.tryFind tag |> Option.defaultValue "Unknown"
            let kind =
                if tag=0xC0uy || tag=0xC4uy then
                    match data[1] with
                    | 1uy -> name+"Normal"
                    | 2uy -> if tag=0xC0uy then "GetRequestNext" else "GetResponseWithDataBlock"
                    | 3uy -> name+"WithList"
                    | _ -> invalidOp $"未知 {name} 类型"
                else name
            let x = span (node kind) offset data.Length
            let direction =
                if name.Contains "Response" || name="AARE" || name="RLRE" then "服务端应答"
                elif name="Unknown" then "方向未知" else "客户端请求"
            match tag with
            | 0x60uy | 0x61uy | 0x62uy | 0x63uy ->
                this.Reset()
                association x offset data
            | 0xD8uy ->
                exact data 3
                field x "StateError" (offset+1) 1 data[1]
                field x "ServiceError" (offset+2) 1 data[2]
            | 0xC0uy | 0xC4uy ->
                let invoke = data[2]
                field x "InvokeIdAndPriority" (offset+2) 1 (hexByte invoke)
                let listed = data[1]=3uy
                if data[1]=2uy then
                    if tag=0xC0uy then
                        exact data 7
                        field x "BlockNumber" (offset+3) 4 (Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,3)))
                    else this.ReadBlock x number src dst offset data
                elif tag=0xC0uy then
                    blocks <- blocks.Remove((dst,src,0xC4uy,invoke))
                    let items,finish = AttributeRequest.descriptors listed data 3
                    exact data finish
                    for i,a in Array.indexed items do descriptor x offset data (finish-(items.Length-i)*10) a
                    let key = src,dst,tag,invoke
                    let target = items |> Array.map (fun a -> $"{a.Class}/{a.Name}/{a.Index}") |> String.concat ", "
                    pending <- Map.add key (if pending.ContainsKey key then None else Some(number,target)) pending
                else
                    let count,start = if listed then AttributeRequest.length data 3 else 1,3
                    let mutable next = start
                    for _ in 1..count do next <- result x offset data next
                    exact data next
                    let key = dst,src,tag-4uy,invoke
                    match Map.tryFind key pending with
                    | Some(Some(n,target)) -> attr x "SourceFrame" n; attr x "Target" target
                    | _ -> ()
                    pending <- Map.remove key pending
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
        member _.Field title tag pos size (v:obj) =
            let text = Analysis.hex raw[pos..pos+size-1]
            let el = child root tag pos size v
            attr el "Raw" text
            rows.Add {Name=title;Start=pos;Length=size;Data=text;Note=string v}
        member _.Issue state pos length reason =
            if status<>ParseStatus.Error then status <- state
            errors.Add {At=pos;Count=length;Message=reason}
            field root "Diagnostic" pos length reason
        member this.Application (conversation:Conversation) number src dst pos (data:byte[]) =
            sensitive <- data.Length>0 && data[0]=0x60uy
            let payload = span (node "Payload") pos data.Length
            root.Add payload
            try
                let app,dir = conversation.Decode number src dst pos data
                direction <- dir
                summary <- app.Name.LocalName
                payload.Add app
                let incomplete = app.Attribute(XName.Get "Incomplete")
                if not (isNull incomplete) then this.Issue ParseStatus.Partial pos data.Length incomplete.Value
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
        member this.Assembled (conversation:Conversation) number src dst pos length sources data =
            try
                let app,dir = conversation.Decode number src dst Int32.MinValue data
                let assembled = node "Reassembled"
                attr assembled "SourceFrames" sources
                assembled.Add app
                root.Add assembled
                direction <- dir
                summary <- "链路重组 · "+app.Name.LocalName
                if app.Name.LocalName="Unknown" then this.Issue ParseStatus.Partial pos length "重组后服务未知"
            with _ ->
                conversation.Reset()
                this.Issue ParseStatus.Partial pos length "重组后载荷不完整"
        member _.Finish() =
            attr root "Status" (string status)
            ParseStep.Frame {Length=raw.Length;Status=status;Direction=direction;Summary=summary;Fields=List.ofSeq rows
                             Xml=Some(root.ToString());Problems=List.ofSeq errors;Sensitive=sensitive}
