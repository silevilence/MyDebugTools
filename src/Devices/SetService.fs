namespace MyDebugTools.Devices.Meter

open System
open Wire

module internal AttributeRequest =
    type Attribute = { Class:int; Name:string; Index:int }
    type Targets =
        | Single of Attribute
        | Listed of Attribute[]
        | EmbeddedList
    type Transfer = {
        Invoke:byte
        Targets:Targets
        Payload:ResizeArray<byte>
        mutable LastNumber:int
        mutable LastRequest:byte[]
    }

    exception Malformed

    // A-XDR lengths precede descriptor lists, value lists and raw block data.
    let length (data:byte[]) offset =
        if offset>=data.Length then raise Malformed
        match data[offset] with
        | n when n<128uy -> int n,offset+1
        | 129uy when offset+1<data.Length -> int data[offset+1],offset+2
        | 130uy when offset+2<data.Length -> u16 data (offset+1),offset+3
        | _ -> raise Malformed

    let blockHeader (data:byte[]) offset =
        if offset+5>data.Length then raise Malformed
        let flag = data[offset]
        if flag<>0uy && flag<>1uy && flag<>255uy then raise Malformed
        flag<>0uy,Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,offset+1))

    let embeddedList (request:byte[]) =
        request[1]=4uy && request.Length>=9 &&
        (request[3]=0uy || (request[3]=1uy && u16 request 4=0))

    let descriptors isList (data:byte[]) offset =
        let count,start = if isList then length data offset else 1,offset
        let finish = start+count*10
        if count=0 || finish>data.Length then raise Malformed
        let targets = Array.init count (fun i ->
            let p = start+i*10
            if data[p+9]<>0uy then raise Malformed
            {Class=u16 data p;Name=Cosem.ln data[p+2..p+7];Index=int data[p+8]})
        targets,finish

    // Split the complete list before writing anything. Only the wire types
    // used by the simulator's Data, Register and Clock objects are writable.
    let values expected (data:byte[]) =
        let count,start = length data 0
        if count<>expected then raise Malformed
        let mutable pos = start
        let result = Array.init count (fun _ ->
            let p = pos
            if p>=data.Length then raise Malformed
            pos <-
                match data[p] with
                | 5uy | 6uy | 23uy -> p+5
                | 24uy -> p+9
                | 9uy ->
                    let n,first = length data (p+1)
                    first+n
                | _ -> raise Malformed
            if pos>data.Length then raise Malformed
            data[p..pos-1])
        if pos<>data.Length then raise Malformed
        result

    let result invoke isList number (codes:byte[]) =
        let tag =
            match isList,number with
            | false,None -> 1uy
            | false,Some _ -> 3uy
            | true,Some _ -> 4uy
            | true,None -> 5uy
        Array.concat [
            [|0xC5uy;tag;invoke|]
            if isList then size codes.Length
            codes
            match number with Some n -> intBytes n | None -> [||]
        ]

open AttributeRequest

/// A long SET belongs to one association. HDLC has already reassembled
/// each frame sequence, and Suite 0 has verified the current block.
type internal SetService(meter:Meter,status:string -> unit) =
    let mutable pending : Transfer option = None
    let reason = function
        | 3uy -> "请检查该属性的写入权限和主站登录方式"
        | 4uy -> "请检查 OBIS、对象类和对应的标识字段"
        | 12uy -> "请检查报文长度、值类型和取值范围"
        | 13uy -> "列表过长，请分成多个列表写入"
        | 17uy -> "数据过长，已停止接收。请缩短数据后从首块重发"
        | 18uy -> "找不到对应的首块，请核对调用标识并从首块重发"
        | _ -> "请检查写入请求"
    let finish level invoke targets number (data:byte[]) =
        let isList,items,parts =
            match targets with
            | Single a -> false,[|a|],[|data|]
            | Listed items -> true,items,values items.Length data
            | EmbeddedList ->
                let items,offset = descriptors true data 0
                true,items,values items.Length data[offset..]
        let codes = meter.WithLock(fun () ->
            Array.map2 (fun a part -> Cosem.write meter level a.Class a.Name a.Index part) items parts)
        match Array.tryFindIndex ((<>) 0uy) codes with
        | None -> status $"SET 已写入 {items.Length} 项"
        | Some i ->
            let code = codes[i]
            let count = Array.sumBy (fun c -> if c=0uy then 1 else 0) codes
            let summary = if isList then $"已写入 {count}/{items.Length} 项，第 {i+1} 项 " else ""
            status $"SET {summary}{items[i].Name} 写入失败（{code}）。{reason code}"
        result invoke isList number codes

    let receive level maxItems (state:Transfer) (request:byte[]) offset =
        if offset+6>request.Length then raise Malformed
        let final,number = blockHeader request offset
        let count,start = length request (offset+5)
        let ack () =
            status $"SET 已收到第 {number} 块，等待下一块，尚未写入"
            Array.append [|0xC5uy;2uy;state.Invoke|] (intBytes number)
        let reject code =
            if code=19uy then status $"SET 块号错误（19）。收到第 {number} 块，请发送第 {state.LastNumber+1} 块"
            else status $"SET 分块写入失败（{code}）。{reason code}"
            match state.Targets with
            | Listed items -> result state.Invoke true (Some number) (Array.create items.Length code)
            | _ -> result state.Invoke false (Some number) [|code|]
        if request=state.LastRequest then ack()
        elif number<>state.LastNumber+1 then reject 19uy
        elif count=0 || start+count<>request.Length then raise Malformed
        else
            // Each field holds at most 188 bytes plus octet-string tag and length.
            let limit =
                match state.Targets with
                | Single _ -> 191
                | Listed items -> items.Length*191+3
                | EmbeddedList -> maxItems*(10+191)+6
            if state.Payload.Count+count>limit then
                pending <- None
                reject 17uy
            else
                state.Payload.AddRange(request[start..])
                if not final then
                    state.LastNumber <- number
                    state.LastRequest <- request
                    pending <- Some state
                    ack()
                else
                    pending <- None
                    let data = state.Payload.ToArray()
                    match state.Targets with
                    | EmbeddedList when fst (length data 0)>maxItems -> reject 13uy
                    | EmbeddedList -> finish level state.Invoke EmbeddedList None data
                    | _ -> finish level state.Invoke state.Targets (Some number) data

    member _.Reset() = pending <- None

    member _.Handle level blockEnabled listEnabled maxPdu (request:byte[]) =
        let kind,invoke = request[1],request[2]
        let reject code =
            status $"SET 写入失败（{code}）。{reason code}"
            result invoke false None [|code|]
        // Allow for the result count, response header and final block number.
        let maxItems = maxPdu-10
        let start targets offset =
            pending <- None
            let state =
                {Invoke=invoke;Targets=targets;Payload=ResizeArray()
                 LastNumber=0;LastRequest=[||]}
            receive level maxItems state request offset
        try
            // Gurux.DLMS 9.0.2612.1401 WriteList wraps the entire list in C1 04
            // blocks. A zero item count or class 0 cannot be a valid normal list.
            let embedded = embeddedList request
            let isList = kind=4uy || kind=5uy
            let blocked = kind=2uy || kind=3uy || kind=5uy || embedded
            if (blocked && not blockEnabled) || (isList && not listEnabled) then
                status "SET 写入失败（3）。请重新连接并协商分块或列表写入"
                result invoke false None [|3uy|]
            elif kind=3uy || embedded then
                if embedded && request[3]=0uy && request[4..7]=intBytes 1 then start EmbeddedList 3
                else
                    match pending with
                    | Some state when state.Invoke=invoke && (state.Targets=EmbeddedList)=embedded ->
                        receive level maxItems state request 3
                    | _ -> reject 18uy
            elif kind=1uy || kind=2uy || isList then
                pending <- None
                let items,offset = descriptors isList request 3
                let targets = if isList then Listed items else Single items[0]
                if isList && items.Length>maxItems then reject 13uy
                elif not blocked then finish level invoke targets None request[offset..]
                else
                    match targets with
                    | Single a ->
                        match Cosem.writeTarget meter level a.Class a.Name a.Index with
                        | Error code -> reject code
                        | Ok _ -> start targets offset
                    | _ -> start targets offset
            else reject 3uy
        with Malformed ->
            pending <- None
            reject 12uy
