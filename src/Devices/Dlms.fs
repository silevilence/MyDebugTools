namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open MyDebugTools.Contracts

open Wire
open System.Security.Cryptography

type Association(meter:Meter,client:int,?ticks:unit -> int64) =
    let now = defaultArg ticks (fun () -> Environment.TickCount64)
    let master = meter.Options.Iec.Masters |> Array.tryFind (fun m -> m.Client=client)
    let protectedMode = master |> Option.exists _.Suite0
    let mutable challenge : (byte[]*byte[]*int64) option = None
    let mutable level = 0
    let status message =
        let mode = if protectedMode then "Suite 0 加密" else "未加密"
        meter.Diagnostic <- $"主站 {client} · {mode} · {message}"
    let mutable connected = false
    let mutable last = now()
    let mutable maxPdu = 4096
    let mutable services = 0uy
    let writes = SetService(meter,status)
    let mutable transferFlags = 0uy
    let mutable readTransfer : (byte*int*byte[]*int) option = None
    let block invoke number (data:byte[]) offset =
        let count = min (maxPdu-12) (data.Length-offset)
        let finish = offset+count
        let final = finish=data.Length
        readTransfer <- if final then None else Some(invoke,number,data,finish)
        status (if final then $"GET 已发送最后一块，共 {number} 块" else $"GET 已发送第 {number} 块，等待主站请求下一块")
        Some (Array.concat [[|0xC4uy;2uy;invoke;byte (Convert.ToInt32 final)|];intBytes number
                            [|0uy|];size count;data[offset..finish-1]])
    let resetTransfers () =
        writes.Reset()
        readTransfer <- None
    let associate request =
        resetTransfers()
        challenge <- None
        connected <- false
        let context = hex (if protectedMode then "060760857405080103" else "060760857405080101")
        let reject = hex "6117A109060760857405080101A203020101A305A10302010D"
        let args = fields ((fields request)[0x60uy])
        let payload = (fields args[0xBEuy])[4uy]
        let incoming,init =
            if protectedMode then
                let m = master.Value
                if Access.missing m || args[0xA1uy]<>context || Map.tryFind 0xA6uy args<>Some (tlv 4uy (hex m.Caller)) then
                    invalidOp "Suite 0 标题或安全配置不匹配。"
                let counter,plain = Gcm.unprotect m payload
                Some counter,plain
            else None,payload
        let authenticated =
            match master with
            | Some m when m.Auth=0 && not (args.ContainsKey 0xACuy) &&
                          (not (args.ContainsKey 0x8Buy) || args[0x8Buy]=hex "60857405080200") -> true
            | Some m when m.Auth=1 && Map.tryFind 0x8Buy args=Some (hex "60857405080201") ->
                match Access.unlock m.Secret,Map.tryFind 0xACuy args with
                | Some secret,Some supplied ->
                    Security.Cryptography.CryptographicOperations.FixedTimeEquals(tlv 0x80uy secret,supplied)
                | _ -> false
            | Some m when m.Auth>1 && not (Access.missing m) &&
                          Map.tryFind 0x8Buy args=Some (Array.append (hex "608574050802") [|byte m.Auth|]) &&
                          (m.Auth=2 || Map.tryFind 0xA6uy args=Some (tlv 4uy (hex m.Caller))) ->
                let peer = (fields args[0xACuy])[0x80uy]
                if peer.Length<8 || peer.Length>64 || (m.Auth=2 && peer.Length<>16) then false
                else
                    challenge <- Some(RandomNumberGenerator.GetBytes 16,peer,now())
                    true
            | _ -> false
        if not authenticated || args[0xA1uy]<>context ||
           init.Length<>14 || init[..8]<>hex "01000000065F1F0400" || init[11] &&& 16uy=0uy || u16 init 12<64 then
            status "拒绝关联，请检查主站地址、认证方式或凭据"
            reject
        else
            let m = master.Value
            incoming |> Option.iter (Counters.accept m)
            let auth =
                match challenge with
                | Some(nonce,_,_) ->
                    status "等待 HLS 双向认证"
                    let title = if m.Auth=2 && not protectedMode then [||] else tlv 0xA4uy (tlv 4uy (hex m.Responder))
                    Array.concat [hex "A305A10302010E";title;hex "880207808907608574050802";[|byte m.Auth|];tlv 0xAAuy (tlv 0x80uy nonce)]
                | None ->
                    level <- m.Auth+1
                    status (if level=1 then "已免密登录" else "LLS 已认证")
                    if protectedMode then Array.append (hex "A305A103020100") (tlv 0xA4uy (tlv 4uy (hex m.Responder)))
                    else hex "A305A103020100"
            let response = hex "0800065F1F040000001010000007"
            let limit = min 4096 (u16 init 12)
            maxPdu <- limit - (if protectedMode then 21 else 0)
            response[10..11] <- word limit
            services <- init[11] &&& 0x19uy
            response[9] <- services
            transferFlags <- init[10] &&& (if services &&& 8uy<>0uy then 0x1Auy else 0x10uy)
            response[8] <- transferFlags
            let response = if protectedMode then Gcm.protect m 0x28uy (Counters.next m) response else response
            connected <- true
            tlv 0x61uy (Array.concat [tlv 0xA1uy context;hex "A203020100";auth;tlv 0xBEuy (tlv 4uy response)])

    let authenticate (request:byte[]) =
        let nonce,peer,since = challenge.Value
        let m = master.Value
        challenge <- None
        connected <- false
        let secret = Access.unlock m.Secret |> Option.defaultValue [||]
        let verify () =
            if m.Auth=5 then Gcm.verify m nonce request[13..]
            else CryptographicOperations.FixedTimeEquals(tlv 9uy (Access.proof m secret nonce peer true),request[13..])
        if now()-since>30000L || not (verify()) then
            status "HLS 验证失败，请核对密码或密钥并在 30 秒内完成认证"
            Some [|0xC7uy;1uy;request[2];3uy;0uy|]
        else
            let proof =
                if m.Auth=5 then Gcm.gmac m true (Counters.next m) peer
                else Access.proof m secret peer nonce false
            connected <- true
            level <- 3
            status "HLS 已双向认证"
            Some (Array.append [|0xC7uy;1uy;request[2];0uy;1uy;0uy|] (tlv 9uy proof))

    // MultipleReferences is negotiated for both SET and GET. A master can
    // read back the same list even if its encoded values span several PDUs.
    let readResponse invoke kind (data:byte[]) =
        readTransfer <- None
        if data.Length+3<=maxPdu then Some (Array.append [|0xC4uy;kind;invoke|] data)
        elif transferFlags &&& 16uy=0uy then
            status "GET 数据过长（14）。请重新连接并协商分块读取"
            Some [|0xC4uy;1uy;invoke;1uy;14uy|]
        else
            let payload = if kind=1uy then data[1..] else data
            block invoke 1 payload 0

    let read cls name index =
        match Cosem.read meter level cls name index with
        | Ok value -> Array.append [|0uy|] value
        | Error code ->
            let hint = if code=3uy then "请检查属性编号和读取权限" else "请检查 OBIS、对象类和对应的标识字段"
            status $"GET 读取 {name} 属性 {index} 失败（{code}）。{hint}"
            [|1uy;code|]

    let service (request:byte[]) =
        match request[0] with
        | 0xC3uy when challenge.IsSome && request[1]=1uy && request[3..12]=hex "000F0000280000FF0101" -> authenticate request
        | _ when challenge.IsSome -> status "请先完成 HLS 认证";Some (hex "D80101")
        | 0xC3uy when services &&& 1uy=0uy -> status "请重新连接并协商 ACTION 方法调用";Some [|0xC7uy;1uy;request[2];3uy;0uy|]
        | 0xC1uy when services &&& 8uy=0uy -> status "请重新连接并协商 SET 写入";Some [|0xC5uy;1uy;request[2];3uy|]
        | 0xC3uy when request.Length>=13 && request[1]=1uy ->
            let code = Cosem.action meter level (u16 request 3) (Cosem.ln request[5..10]) (int request[11]) request[12..]
            match code with
            | 0uy -> status "ACTION 方法已执行"
            | 3uy -> status "ACTION 调用失败（3）。请检查方法调用权限和主站登录方式"
            | 4uy -> status "ACTION 调用失败（4）。请检查目标 OBIS、方法编号和标识字段"
            | _ -> status $"ACTION 调用失败（{code}）。请检查参数类型和取值范围"
            Some [|0xC7uy;1uy;request[2];code;0uy|]
        | 0xC1uy when request.Length>=3 ->
            Some (writes.Handle level (transferFlags &&& 8uy<>0uy) (transferFlags &&& 2uy<>0uy) maxPdu request)
        | 0xC0uy when request.Length=7 && request[1]=2uy ->
            match readTransfer with
            | Some(id,num,data,offset) when id=request[2] && intBytes num=request[3..] -> block id (num+1) data offset
            | _ -> status "GET 续块请求不匹配（19）。请核对调用标识和上一块的块号";Some [|0xC4uy;1uy;request[2];1uy;19uy|]
        | 0xC0uy when request.Length=13 && request[1]=1uy && request[12]=0uy ->
            let name = Cosem.ln request[5..10]
            let data = meter.WithLock(fun () -> read (u16 request 3) name (int request[11]))
            if data[0]=0uy then status $"GET 已读取 {name} 属性 {request[11]}"
            readResponse request[2] 1uy data
        | 0xC0uy when request.Length>=4 && request[1]=3uy && transferFlags &&& 2uy<>0uy ->
            try
                let targets,finish = AttributeRequest.descriptors true request 3
                if finish<>request.Length then raise AttributeRequest.Malformed
                let values = meter.WithLock(fun () ->
                    targets |> Array.map (fun a -> read a.Class a.Name a.Index))
                if Array.forall (fun (item:byte[]) -> item[0]=0uy) values then status $"GET 已读取 {targets.Length} 项"
                readResponse request[2] 3uy (Array.append (size targets.Length) (Array.concat values))
            with AttributeRequest.Malformed -> status "GET 列表格式错误（12）。请检查属性数量和报文长度";Some [|0xC4uy;1uy;request[2];1uy;12uy|]
        | _ -> Some (hex "D80102")

    let encrypted (m:Master) (packet:byte[]) =
        let tag = packet[0]
        if not (List.contains tag [0xC8uy;0xC9uy;0xCBuy]) then invalidOp "已启用 Suite 0，拒绝明文。"
        let counter,plain = Gcm.unprotect m packet
        let nested = challenge.IsSome && m.Auth=5 && plain[0]=0xC3uy && plain[3..12]=hex "000F0000280000FF0101"
        if nested then
            if plain.Length<>32 || Gcm.count plain[15..]>=counter then invalidOp "GMAC 与外层保护需分别递增计数。"
        else Counters.accept m counter
        // Persist a reply nonce before committing any business operation.
        let reserved = if nested then None else Some(Counters.next m)
        let answer = service plain
        if nested && connected then Counters.accept m counter
        let tx = reserved |> Option.defaultWith (fun () -> Counters.next m)
        answer |> Option.map (Gcm.protect m (tag+4uy) tx)

    member _.Expired = now()-last>60000L
    member this.Handle (request:byte[]) =
        if this.Expired then
            connected <- false
            resetTransfers()
            challenge <- None
            status "关联已超时"
        last <- now()
        try
            match request[0] with
            | 0x60uy -> Some (associate request)
            | _ when not connected && protectedMode -> None
            | _ when not connected -> Some (hex "D80101")
            | 0x62uy ->
                connected <- false
                resetTransfers()
                challenge <- None
                status "已断开关联"
                Some (hex "6303800100")
            | _ when protectedMode -> encrypted master.Value request
            | _ -> service request
        with
        | :? InvalidOperationException as e -> status e.Message;None
        | :? AuthenticationTagMismatchException -> status "Suite 0 标签校验失败";None
        | :? IO.IOException | :? UnauthorizedAccessException | :? CryptographicException | :? FormatException ->
            status "安全状态不可用，请检查密钥和计数记录";None
        | :? IndexOutOfRangeException | :? KeyNotFoundException -> status "报文格式不完整";None

type Iec(meter:Meter) =
    let hdlc = Hdlc.Server(meter,fun client -> Association(meter,client).Handle)
    let sessions = Dictionary<string*int,Association>()
    let wrapper source (input:ReadOnlyMemory<byte>) =
        let b = input.Span
        if b[0]<>0uy || (b.Length>1 && b[1]<>1uy) then MeterFrame.Unrecognized
        elif b.Length<8 then MeterFrame.Incomplete
        else
            let header = input.Slice(0,8).ToArray()
            let client,target,n = u16 header 2,u16 header 4,u16 header 6
            if n=0 || n>4096 then MeterFrame.Complete(8,fun () -> None)
            elif b.Length<8+n then MeterFrame.Incomplete
            else
                MeterFrame.Complete(8+n,fun () ->
                    if target<>meter.Options.Iec.Port || client=0 then None
                    else
                        let key = source,client
                        let session =
                            match sessions.TryGetValue key with
                            | true,s -> s
                            | _ ->
                                let s = Association(meter,client)
                                if input.Span[8]=0x60uy then sessions[key] <- s
                                s
                        session.Handle(input.Slice(8,n).ToArray())
                        |> Option.map (fun p -> Array.concat [word 1;word target;word client;word p.Length;p]))
    member _.Protocols source : MeterProtocol[] =
        [|{Id="iec46";Title="IEC 62056-46（HDLC）";PageId="devices";PointId="meterProtocol"
           MinVersion=1;MaxVersion=1;Probe=hdlc.Probe source}
          {Id="iec47";Title="IEC 62056-47（Wrapper）";PageId="devices";PointId="meterProtocol"
           MinVersion=1;MaxVersion=1;Probe=fun _ input -> wrapper source input}|]
    member _.Trim live =
        hdlc.Trim live
        for (source,client) as k in Seq.toArray sessions.Keys do
            if not (live source) || sessions[k].Expired then sessions.Remove k |> ignore
    member _.Clear() = sessions.Clear();hdlc.Clear()
