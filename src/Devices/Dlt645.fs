namespace MyDebugTools.Devices.Meter

open System
open MyDebugTools.Contracts

module Dlt645 =
    let checksum (frame:byte[]) length =
        let mutable sum = 0uy
        for i in 0..length-1 do sum <- sum+frame[i]
        sum

    let private response address code (data:byte[]) =
        let frame = Array.concat [[|0x68uy|];address;[|0x68uy;code;byte data.Length|]
                                  Array.map ((+) 0x33uy) data;[|0uy;0x16uy|]]
        frame[frame.Length-2] <- checksum frame (frame.Length-2)
        Some frame

    let address (frame:byte[]) = frame[1..6]
    let dataBytes (frame:byte[]) = frame[10..frame.Length-3] |> Array.map (fun b -> b-0x33uy)
    let identifier (data:byte[]) = Array.rev data[..3] |> Convert.ToHexString
    let frameSize (input:ReadOnlyMemory<byte>) =
        let b = input.Span
        if b.Length=0 then ValueNone
        elif b[0]<>0x68uy || (b.Length>=8 && b[7]<>0x68uy) then ValueSome 0
        elif b.Length<10 then ValueNone
        else ValueSome (12+int b[9])

    let private execute (meter:MeterContext) prefixed (frame:byte[]) =
        let target = address frame
        let address = Convert.FromHexString meter.Address |> Array.rev
        let code = frame[8]
        let reply = response address
        let error n = reply (code ||| 0xC0uy) [|n|]
        let data = dataBytes frame
        let id () = identifier data
        let wildcard = Array.create 6 0xAAuy
        // Only high address bytes may be omitted in a shortened read address.
        let prefix = target |> Array.takeWhile ((<>) 0xAAuy)
        let matches = prefix=address[..prefix.Length-1] && Array.forall ((=) 0xAAuy) target[prefix.Length..]
        match code with
        | _ when prefixed && not meter.AllowFE -> None
        | 0x13uy when target=wildcard && data.Length=0 -> reply 0x93uy address
        | 0x11uy when matches ->
            if data.Length<>4 then error 1uy
            else
                match meter.ReadValue (id()) with
                | Some value -> reply 0x91uy (Array.append data value)
                | None -> error 2uy
        | 0x14uy when target=address ->
            if data.Length<=12 || data.Length>200 then error 1uy
            elif meter.WritePassword |> Option.exists (fun pw -> Convert.FromHexString pw<>data[4..7]) then error 4uy
            else
                match meter.WriteValue (id()) data[12..] with
                | Ok () -> reply 0x94uy [||]
                | Error _ -> error 1uy
        | _ -> None

    let probe meter (input:ReadOnlyMemory<byte>) =
        let bytes = input.Span
        let mutable start = 0
        while start<bytes.Length && bytes[start]=0xFEuy do start <- start+1
        if start>4 then MeterFrame.Complete(start-4,fun () -> None)
        else
            match frameSize (input.Slice start) with
            | ValueSome 0 -> MeterFrame.Unrecognized
            | ValueNone -> MeterFrame.Incomplete
            | ValueSome length when bytes.Length-start<length -> MeterFrame.Incomplete
            | ValueSome length ->
                let frame = input.Slice(start,length).ToArray()
                if frame[length-1]<>0x16uy then MeterFrame.Unrecognized
                elif frame[length-2]<>checksum frame (length-2) then MeterFrame.Complete(start+length,fun () -> None)
                else MeterFrame.Complete(start+length,fun () -> execute meter (start>0) frame)

    let definition : MeterProtocol =
        {Id="dlt645.2007";Title="DL/T 645-2007";PageId="devices";PointId="meterProtocol"
         MinVersion=1;MaxVersion=1;Probe=probe}
