namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open MyDebugTools.Contracts

open Wire

type Association(meter:Meter,client:int) =
    let master = meter.Options.Iec.Masters |> Array.tryFind (fun m -> m.Client=client)
    let mutable level = 0
    let status message = meter.Diagnostic <- $"主站 {client} · {message}"
    let mutable connected = false
    let mutable last = Environment.TickCount64
    let mutable maxPdu = 4096
    let mutable blocks = false
    let mutable transfer : (byte*int*byte[]*int) option = None
    let block invoke number (data:byte[]) offset =
        let count = min (maxPdu-12) (data.Length-offset)
        let finish = offset+count
        let final = finish=data.Length
        transfer <- if final then None else Some(invoke,number,data,finish)
        Some (Array.concat [[|0xC4uy;2uy;invoke;byte (Convert.ToInt32 final)|];intBytes number
                            [|0uy|];size count;data[offset..finish-1]])
    let associate request =
        transfer <- None
        connected <- false
        let context = hex "060760857405080101"
        let reject = hex "6117A109060760857405080101A203020101A305A10302010D"
        let args = fields ((fields request)[0x60uy])
        let init = (fields args[0xBEuy])[4uy]
        let authenticated =
            match master with
            | Some m when m.Auth=0 && not (args.ContainsKey 0x8Buy || args.ContainsKey 0xACuy) -> true
            | Some m when m.Auth=1 && Map.tryFind 0x8Buy args=Some (hex "60857405080201") ->
                match Access.unlock m.Secret,Map.tryFind 0xACuy args with
                | Some secret,Some supplied ->
                    Security.Cryptography.CryptographicOperations.FixedTimeEquals(tlv 0x80uy secret,supplied)
                | _ -> false
            | _ -> false
        if not authenticated || args[0xA1uy]<>context ||
           init.Length<>14 || init[..8]<>hex "01000000065F1F0400" || init[11] &&& 16uy=0uy || u16 init 12<64 then
            status "拒绝关联，请检查主站地址、认证方式或凭据"
            reject
        else
            connected <- true
            level <- master.Value.Auth+1
            status (if level=1 then "免密已关联" else "LLS 已认证")
            let response = hex "0800065F1F040000001010000007"
            maxPdu <- min 4096 (u16 init 12)
            response[8] <- init[10] &&& 16uy
            response[9] <- init[11] &&& 0x19uy
            blocks <- response[8]<>0uy
            tlv 0x61uy (Array.concat [tlv 0xA1uy context;hex "A203020100A305A103020100";tlv 0xBEuy (tlv 4uy response)])

    member _.Expired = Environment.TickCount64-last>60000L
    member this.Handle (request:byte[]) =
        if this.Expired then connected <- false
        last <- Environment.TickCount64
        try
            match request[0] with
            | 0x60uy -> Some (associate request)
            | _ when not connected -> Some (hex "D80101")
            | 0x62uy -> connected <- false; status "已释放"; Some (hex "6303800100")
            | 0xC3uy when request.Length>=13 && request[1]=1uy ->
                let code = Cosem.action meter level (u16 request 3) (Cosem.ln request[5..10]) (int request[11]) request[12..]
                if code<>0uy then status $"ACTION 被拒绝 · 结果 {code}"
                Some [|0xC7uy;1uy;request[2];code;0uy|]
            | 0xC1uy when request.Length>=14 && request[1]=1uy && request[12]=0uy ->
                let code = Cosem.write meter level (u16 request 3) (Cosem.ln request[5..10]) (int request[11]) request[13..]
                if code<>0uy then status $"SET 被拒绝 · 结果 {code}"
                Some [|0xC5uy;1uy;request[2];code|]
            | 0xC0uy when request.Length=7 && request[1]=2uy ->
                match transfer with
                | Some(id,num,data,offset) when id=request[2] && intBytes num=request[3..] -> block id (num+1) data offset
                | _ -> Some [|0xC4uy;1uy;request[2];1uy;19uy|]
            | 0xC0uy when request.Length=13 && request[1]=1uy && request[12]=0uy ->
                transfer <- None
                let head = [|0xC4uy;1uy;request[2]|]
                match Cosem.read meter level (u16 request 3) (Cosem.ln request[5..10]) (int request[11]) with
                | Ok value when value.Length+4>maxPdu ->
                    if blocks then block request[2] 1 value 0 else Some (Array.append head [|1uy;14uy|])
                | Ok value -> Some (Array.concat [head;[|0uy|];value])
                | Error code -> status "读取被拒绝，请检查对象与权限"; Some (Array.append head [|1uy;code|])
            | _ -> Some (hex "D80102")
        with
        | :? InvalidOperationException | :? IndexOutOfRangeException | :? KeyNotFoundException -> None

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
            if n=0 || n>4096 then MeterFrame.Unrecognized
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
                                sessions[key] <- s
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
