namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open MyDebugTools.Contracts
open Wire

module Hdlc =
    let private fcs (bytes:byte[]) =
        let mutable crc = 65535
        for b in bytes do
            crc <- crc ^^^ int b
            for _ in 1..8 do
                crc <- (crc >>> 1) ^^^ (if crc &&& 1=0 then 0 else 0x8408)
        word (crc ^^^ 65535) |> Array.rev

    let private frame addresses control segmented (info:byte[]) =
        let extra = if info.Length=0 then 0 else info.Length+2
        let format = (if segmented then 0xA800 else 0xA000) + Array.length addresses+5+extra
        let head = Array.concat [word format;addresses;[|control|]]
        let body = if extra=0 then head else Array.concat [head;fcs head;info]
        Array.concat [[|126uy|];body;fcs body;[|126uy|]]

    // A window of one lets us retransmit the last reply without re-running the APDU.
    type Link(handle:byte[] -> byte[] option) =
        let mutable tx,rx = 0,0
        let mutable limit,inputLimit = 128,128
        let mutable pending = [||] : byte[]
        let mutable incoming = [||] : byte[]
        let mutable last = Environment.TickCount64
        let mutable previous = [||] : byte[]
        let mutable sent = None
        member _.Expired = Environment.TickCount64-last>60000L
        member _.Receive addresses (raw:byte[]) control (info:byte[]) =
            let reply = frame addresses
            let ack () = byte (rx*32+17)
            let send () =
                let count = min pending.Length limit
                let part = pending[..count-1]
                pending <- pending[count..]
                let code = byte (rx*32+tx*2+16)
                tx <- (tx+1)%8
                Some (reply code (pending.Length>0) part)
            let respond () =
                match control with
                | 0x93uy ->
                    if info.Length>0 then
                        if info[..1]<>hex "8180" || int info[2]<>info.Length-3 then invalidOp "建链参数错误"
                        let args = fields info[3..]
                        let maxInfo tag =
                            match Map.tryFind tag args with
                            | None -> 128
                            | Some bytes ->
                                let n = if bytes.Length=1 then int bytes[0] else u16 bytes 0
                                if n<16 then invalidOp "信息帧太短"
                                min n 1024
                        limit <- maxInfo 6uy
                        inputLimit <- maxInfo 5uy
                    let params' = Array.concat [tlv 5uy (word limit);tlv 6uy (word inputLimit);hex "070400000001080400000001"]
                    Some (reply 0x73uy false (Array.append (hex "8180") (Array.append [|byte params'.Length|] params')))
                | 0x53uy -> Some (reply 0x73uy false [||])
                | c when int c >>> 5<>tx -> None
                | c when c &&& 15uy=1uy && pending.Length>0 -> send()
                | c when c &&& 15uy=byte (2*rx) && pending.Length=0 && info.Length<=inputLimit && info.Length>0 ->
                    if incoming.Length+info.Length>4099 then
                        incoming <- [||]
                        invalidOp "请求过长"
                    incoming <- Array.append incoming info
                    rx <- (rx+1)%8
                    if raw[1] &&& 8uy<>0uy then Some (reply (ack()) false [||])
                    else
                        let data = incoming
                        incoming <- [||]
                        if data[..2]<>hex "E6E600" then None
                        else
                            match handle data[3..] with
                            | None -> None
                            | Some p ->
                                pending <- Array.append (hex "E6E700") p
                                send()
                | _ -> None
            if previous=raw then sent
            else
                let result = respond()
                if result.IsSome then
                    previous <- raw
                    sent <- result
                    last <- Environment.TickCount64
                result

    type Server(meter:Meter,session:int -> (byte[] -> byte[] option)) =
        let links = Dictionary<string*int,Link>()
        let receive source (raw:byte[]) =
            let n = raw.Length
            if fcs raw[1..n-4]<>raw[n-3..n-2] then None
            else
                let mutable pos,address = 3,0
                while pos=3 || (pos<7 && raw[pos-1] &&& 1uy=0uy) do
                    address <- address*128 + int raw[pos]/2
                    pos <- pos+1
                let client = int raw[pos]/2
                let c = raw[pos+1]
                let key = source,client
                let hasInfo = n>pos+5
                if (pos=6 || raw[pos-1] &&& 1uy=0uy || raw[pos] &&& 1uy=0uy ||
                    client=0 || address<>meter.Options.Iec.Address || n<pos+5 ||
                    (hasInfo && raw[pos+2..pos+3]<>fcs raw[1..pos+1])) then None
                else
                    let info = if hasInfo then raw[pos+4..n-4] else [||]
                    let addresses = Array.append [|raw[pos]|] raw[3..pos-1]
                    if c=0x93uy then
                        let link = Link(session client)
                        let result = link.Receive addresses raw c info
                        links[key] <- link
                        result
                    else
                        match links.TryGetValue key with
                        | true,link when not link.Expired ->
                            let result = link.Receive addresses raw c info
                            if c=0x53uy then links.Remove key |> ignore
                            result
                        | _ -> None
        member _.Probe source _ (input:ReadOnlyMemory<byte>) =
            let b = input.Span
            if b[0]<>126uy || (b.Length>=2 && b[1] &&& 0xF0uy<>0xA0uy) then MeterFrame.Unrecognized
            elif b.Length<3 then MeterFrame.Incomplete
            else
                let n = int (b[1] &&& 7uy)*256+int b[2]+2
                if n<9 then MeterFrame.Unrecognized
                elif b.Length<n then MeterFrame.Incomplete
                elif b[n-1]<>126uy then MeterFrame.Unrecognized
                else
                    MeterFrame.Complete(n,fun () ->
                        try receive source (input.Slice(0,n).ToArray())
                        with
                        | :? InvalidOperationException | :? IndexOutOfRangeException -> None)
        member _.Trim live =
            for (source,_) as key in Seq.toArray links.Keys do
                if not (live source) || links[key].Expired then links.Remove key |> ignore
        member _.Clear() = links.Clear()
