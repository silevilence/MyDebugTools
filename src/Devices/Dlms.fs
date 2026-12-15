namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open MyDebugTools.Contracts

module Wire =
    let hex (s:string) = Convert.FromHexString s
    let word (n:int) = [|byte (n >>> 8); byte n|]
    let u16 (data:byte[]) i = int data[i]*256 + int data[i+1]
    let size n =
        if n<128 then [|byte n|]
        elif n<256 then [|129uy;byte n|]
        else Array.append [|130uy|] (word n)
    let tlv tag (data:byte[]) = Array.concat [[|tag|];size data.Length;data]

    // ACSE uses definite BER lengths. Reject truncated and duplicate fields.
    let fields (data:byte[]) =
        let mutable i = 0
        let mutable result = Map.empty
        while i<data.Length do
            let tag = data[i]
            let n = int data[i+1]
            i <- i+2
            let length =
                match n with
                | 129 -> i <- i+1; int data[i-1]
                | 130 -> i <- i+2; u16 data (i-2)
                | _ when n<128 -> n
                | _ -> invalidOp "无效长度"
            if i+length>data.Length || Map.containsKey tag result then invalidOp "无效关联字段"
            result <- Map.add tag data[i..i+length-1] result
            i <- i+length
        result

open Wire

module Cosem =
    let serial = "0.0.96.1.0.255"
    let energy = "1.0.1.8.0.255"
    let ln (data:byte[]) = data |> Array.map string |> String.concat "."
    let read (meter:Meter) cls name attr =
        match cls,name,attr with
        | 1,n,2 when n=serial -> Ok (tlv 10uy (Text.Encoding.ASCII.GetBytes meter.Options.Address))
        | 3,n,a when n=energy ->
            match meter.Find "00010000" with
            | Some r when r.Types=[|"BCD4.2"|] ->
                match a with
                | 2 ->
                    let raw = Int32.Parse(r.Values[0].Replace(".",""))
                    Ok (Array.append [|5uy|] (BitConverter.GetBytes(Net.IPAddress.HostToNetworkOrder raw)))
                | 3 -> Ok (hex "02020F01161E")
                | _ -> Error 3uy
            | _ -> Error 4uy
        | _ -> Error 4uy

type Association(meter:Meter,client:int) =
    let mutable connected = false
    let mutable last = Environment.TickCount64
    let associate request =
        connected <- false
        let context = hex "060760857405080101"
        let reject = hex "6117A109060760857405080101A203020101A305A10302010D"
        let args = fields ((fields request)[0x60uy])
        let init = (fields args[0xBEuy])[4uy]
        if client<>16 || args[0xA1uy]<>context || args.ContainsKey 0x8Buy ||
           init.Length<>14 || init[..8]<>hex "01000000065F1F0400" || init[11] &&& 16uy=0uy || u16 init 12<64 then reject
        else
            connected <- true
            let response = hex "0800065F1F040000001010000007"
            tlv 0x61uy (Array.concat [tlv 0xA1uy context;hex "A203020100A305A103020100";tlv 0xBEuy (tlv 4uy response)])

    member _.Expired = Environment.TickCount64-last>60000L
    member this.Handle (request:byte[]) =
        if this.Expired then connected <- false
        last <- Environment.TickCount64
        try
            match request[0] with
            | 0x60uy -> Some (associate request)
            | _ when not connected -> Some (hex "D80101")
            | 0x62uy -> connected <- false; Some (hex "6303800100")
            | 0xC0uy when request.Length=13 && request[1]=1uy && request[12]=0uy ->
                let head = [|0xC4uy;1uy;request[2]|]
                match Cosem.read meter (u16 request 3) (Cosem.ln request[5..10]) (int request[11]) with
                | Ok value -> Some (Array.concat [head;[|0uy|];value])
                | Error code -> Some (Array.append head [|1uy;code|])
            | _ -> Some (hex "D80102")
        with
        | :? InvalidOperationException | :? IndexOutOfRangeException | :? KeyNotFoundException -> None

type Iec(meter:Meter) =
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
        [|{Id="iec47";Title="IEC 62056-47（Wrapper）";PageId="devices";PointId="meterProtocol"
           MinVersion=1;MaxVersion=1;Probe=fun _ input -> wrapper source input}|]
    member _.Trim live =
        for (source,client) as k in Seq.toArray sessions.Keys do
            if not (live source) || sessions[k].Expired then sessions.Remove k |> ignore
    member _.Clear() = sessions.Clear()
