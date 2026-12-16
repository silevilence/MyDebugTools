namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open MyDebugTools.Contracts

module Wire =
    let hex (s:string) = Convert.FromHexString s
    let word (n:int) = [|byte (n >>> 8); byte n|]
    let u16 (data:byte[]) i = int data[i]*256 + int data[i+1]
    let wrapperHeader (input:ReadOnlyMemory<byte>) =
        let b = input.Span
        if b[0]<>0uy || (b.Length>1 && b[1]<>1uy) then ValueSome None
        elif b.Length<8 then ValueNone
        else
            let header = input.Slice(0,8).ToArray()
            ValueSome (Some (u16 header 2,u16 header 4,u16 header 6))
    let intBytes (n:int) = BitConverter.GetBytes(Net.IPAddress.HostToNetworkOrder n)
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
