namespace MyDebugTools.Devices.Modbus

open System
open System.Globalization

/// Format and order indices are part of saved device settings.
[<CLIMutable>]
type Target = { Area:int; Address:int; Format:int; Order:int }

module RegisterValue =
    let formats = [|"UInt16";"Int16";"HEX";"UInt32";"Int32";"Float32";"HEX32"|]
    let orders = [|"ABCD";"CDAB";"BADC";"DCBA"|]
    let width t = if t.Area>2 && t.Format>=3 then 2 else 1
    let valid t =
        t.Area>=1 && t.Area<=4 && t.Format>=0 && t.Format<formats.Length &&
        t.Order>=0 && t.Order<orders.Length && t.Address>=0 && t.Address<=65536-width t

    // Each permutation is its own inverse. The Modbus words themselves stay big-endian.
    let private reorder order (bits:uint32) =
        let n = if order=1 || order=3 then (bits <<< 16) ||| (bits >>> 16) else bits
        if order>=2 then ((n &&& 0x00ff00ffu) <<< 8) ||| ((n &&& 0xff00ff00u) >>> 8)
        else n

    let decode t (words:int[]) i =
        if t.Area<=2 then float words[i]
        elif width t=1 then
            if t.Format=1 then float (int16 words[i]) else float words[i]
        else
            let bits = reorder t.Order ((uint32 words[i] <<< 16) ||| uint32 words[i+1])
            match t.Format with
            | 4 -> float (int32 bits)
            | 5 -> float (BitConverter.UInt32BitsToSingle bits)
            | _ -> float bits

    let display t (v:float) =
        if t.Area<=2 then string (int v)
        else
            match t.Format with
            | 2 -> sprintf "%04X" (uint16 v)
            | 5 -> (float32 v).ToString("G",CultureInfo.InvariantCulture)
            | 6 -> sprintf "%08X" (uint32 v)
            | _ -> v.ToString("F0",CultureInfo.InvariantCulture)

    let parse t (input:string) =
        let text = (string input).Trim()
        let bits =
            match (if t.Area<=2 then -1 else t.Format) with
            | 2 | 6 ->
                let hex = if text.StartsWith("0x",StringComparison.OrdinalIgnoreCase) then text.Substring(2) else text
                match UInt32.TryParse(hex,NumberStyles.HexNumber,CultureInfo.InvariantCulture) with
                | true,n when width t=2 || n<=65535u -> n
                | _ -> invalidOp (if width t=2 then "请输入 00000000 到 FFFFFFFF 的十六进制数" else "请输入 0000 到 FFFF 的十六进制数")
            | 5 ->
                match Single.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture) with
                | true,n when Single.IsFinite n -> BitConverter.SingleToUInt32Bits n
                | _ -> invalidOp "请输入有效的 Float32 数值，例如 23.5"
            | fmt ->
                let low,high =
                    match fmt with
                    | -1 -> 0L,1L
                    | 1 -> -32768L,32767L
                    | 3 -> 0L,4294967295L
                    | 4 -> -2147483648L,2147483647L
                    | _ -> 0L,65535L
                match Int64.TryParse text with
                | true,n when n>=low && n<=high -> uint32 n
                | _ -> invalidOp $"请输入 {low} 到 {high} 之间的整数"
        if width t=1 then [|int (bits &&& 65535u)|]
        else
            let raw = reorder t.Order bits
            [|int (raw >>> 16);int (raw &&& 65535u)|]
