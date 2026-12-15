namespace MyDebugTools.Devices.Meter

open System
open Wire

module Cosem =
    let serial = Obis.serial
    let energy = "1.0.1.8.0.255"
    let ln (data:byte[]) = data |> Array.map string |> String.concat "."
    let logical (m:Mapping) = m.Ln.Split('.') |> Array.map Byte.Parse |> tlv 9uy
    let common (m:Mapping) = Obis.common |> Array.contains m
    let factor (m:Mapping) =
        if common m then pown 10M (Int32.Parse(m.Kind.Split('.')[1]))
        else pown 10M (-m.Scale)
    let encode (m:Mapping) (v:string) =
        let ci = Globalization.CultureInfo.InvariantCulture
        if m.Kind.StartsWith "Hex" then tlv 9uy (hex v)
        elif m.Kind="Float32" && m.Scale=0 then
            Array.append [|23uy|] (intBytes (BitConverter.SingleToInt32Bits(Single.Parse(v,ci))))
        elif m.Class=1 && m.Kind.Contains "." then
            let n = Double.Parse(v,ci)
            if Decimal.Parse(n.ToString("R",ci),Globalization.NumberStyles.Float,ci)<>Decimal.Parse(v,ci) then invalidOp "数值无法精确表达"
            Array.append [|24uy|] (BitConverter.GetBytes(Net.IPAddress.HostToNetworkOrder(BitConverter.DoubleToInt64Bits n)))
        else
            let value = Decimal.Parse(v,Globalization.NumberStyles.Float,ci)
            if m.Kind="Float32" && float32 value<>Single.Parse(v,ci) then invalidOp "数值无法精确表达"
            let raw = value*factor m
            if Decimal.Truncate raw<>raw then invalidOp "调整倍率以保留小数精度"
            if m.Kind="UInt32" then Array.append [|6uy|] (intBytes (int (uint32 raw)))
            else Array.append [|5uy|] (intBytes (int raw))
    let resolve (meter:Meter) (m:Mapping) =
        if m.Class=8 then meter.Clock |> Result.map (fun dt -> dt.ToString("yyyy-MM-dd HH:mm:ss"))
        elif m.Source="" then Ok ""
        else
            match meter.Find m.Source with
            | Some r when m.Field<r.Types.Length && r.Types[m.Field]=m.Kind && (not (common m) || r.Types.Length=1) ->
                try
                    encode m r.Values[m.Field] |> ignore
                    Ok r.Values[m.Field]
                with
                | :? OverflowException -> Error "数值溢出"
                | :? InvalidOperationException as e -> Error e.Message
            | Some _ -> Error "字段位置或类型不匹配"
            | None -> Error "缺少源标识"
    let all (meter:Meter) = Array.append Obis.common meter.Options.Iec.Mappings
    let objects meter = all meter |> Array.filter (fun m -> resolve meter m |> Result.isOk)
    let describe (meter:Meter) =
        all meter |> Array.choose (fun m ->
            match resolve meter m with
            | Error msg when m.Class=8 -> Some $"{m.Ln}   电表时钟不可用 · {msg}"
            | Ok v when m.Class=8 -> Some $"{m.Ln}   电表时钟 Clock   {v}"
            | Error _ when common m && (meter.Find m.Source).IsNone -> None
            | Error msg -> Some $"{m.Ln}   {m.Label}   标识 {m.Source} 的字段 {m.Field+1} 不可用 · {msg}"
            | Ok _ when m.Class=15 -> Some $"{m.Ln}   对象目录 · Association LN"
            | Ok _ when m.Source="" -> Some $"{m.Ln}   表号 · Data   {meter.Options.Address}"
            | Ok v ->
                let unit = Obis.unitName m.Unit
                let kind = if m.Class=1 then "Data" else $"Register · ×10^{m.Scale} {unit}"
                let display =
                    if not (common m) then v
                    elif m.Unit>=27 && m.Unit<=30 then $"{v} k{unit}"
                    else $"{v} {unit}"
                let aliases =
                    [ for other in all meter do
                        if other.Source=m.Source && other.Field=m.Field && other.Ln<>m.Ln then other.Ln
                      for op in meter.Options.Iec.Methods do
                        if op.Source=m.Source && op.Field=m.Field then $"{op.Ln} 方法 {op.Number}" ]
                let shared = if aliases.IsEmpty then "" else " · 共用字段："+String.concat "、" aliases
                Some $"{m.Ln}   {m.Label}   {display}   ·   标识 {m.Source} 的字段 {m.Field+1}（{m.Kind}）   ·   {kind}{shared}")
        |> String.concat Environment.NewLine

    let attributes (m:Mapping) = if m.Class=3 then [1;2;3] else [1;2]
    let sequence (entries:byte[][]) = Array.concat [[|1uy|];size entries.Length;Array.concat entries]
    let canRead (meter:Meter) level (m:Mapping) attr =
        Access.allowed level (Access.rule meter.Options.Iec.Rules m.Ln attr).Read
    let canWrite (meter:Meter) level (m:Mapping) attr =
        attr=2 && (m.Source<>"" || m.Class=8) && Access.allowed level (Access.rule meter.Options.Iec.Rules m.Ln attr).Write
    let rights meter level m attr =
        (if canRead meter level m attr then 1uy else 0uy) ||| (if canWrite meter level m attr then 2uy else 0uy)
    let methods (meter:Meter) (m:Mapping) =
        let configured =
            meter.Options.Iec.Methods |> Array.filter (fun op ->
                op.Ln=m.Ln && op.Class=m.Class &&
                (op.Source="" || (meter.Find op.Source |> Option.exists (fun r -> Array.tryItem op.Field r.Types=Some op.Kind))))
        if m.Class=8 && configured.Length=0 then [|Obis.standard 8 m.Ln 6|]
        elif m.Class=3 && not (configured |> Array.exists (fun op -> op.Number=1)) then
            Array.append [|Obis.standard 3 m.Ln 1|] configured
        else configured

    let directory meter level =
        objects meter
        |> Array.filter (fun m ->
            (attributes m |> List.exists (fun a -> rights meter level m a<>0uy)) ||
            (methods meter m |> Array.exists (fun op -> Access.allowed level op.Minimum)))
        |> Array.map (fun m ->
            let attrs =
                attributes m |> List.map (fun a -> [|2uy;3uy;15uy;byte a;22uy;rights meter level m a;0uy|]) |> List.toArray
            let actions =
                methods meter m |> Array.map (fun op ->
                    [|2uy;2uy;15uy;byte op.Number;22uy;(if Access.allowed level op.Minimum then 1uy else 0uy)|])
            Array.concat [hex "020412";word m.Class;hex "1100";logical m;hex "0202";sequence attrs;sequence actions])
        |> sequence

    let read (meter:Meter) level cls name attr =
        match objects meter |> Array.tryFind (fun m -> m.Ln=name && m.Class=cls) with
        | None -> Error 4uy
        | Some m when not (canRead meter level m attr) -> Error 3uy
        | Some m ->
            match attr with
            | 1 -> Ok (logical m)
            | 2 when cls=8 -> meter.Clock |> Result.map MeterClock.encode |> Result.mapError (fun _ -> 4uy)
            | 2 when cls=15 -> Ok (directory meter level)
            | 2 when name=serial -> Ok (tlv 10uy (Text.Encoding.ASCII.GetBytes meter.Options.Address))
            | 2 ->
                match resolve meter m with
                | Error _ -> Error 4uy
                | Ok v -> Ok (encode m v)
            | 3 when cls=3 -> Ok [|2uy;2uy;15uy;byte m.Scale;22uy;byte m.Unit|]
            | _ -> Error 3uy

    let decode (m:Mapping) (data:byte[]) =
        let ci = Globalization.CultureInfo.InvariantCulture
        let i32 () = Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,1))
        match data[0],data.Length with
        | 9uy,_ when m.Kind.StartsWith "Hex" -> Convert.ToHexString(data[data.Length-Values.size m.Kind..])
        | 23uy,5 -> BitConverter.Int32BitsToSingle(i32()).ToString("R",ci)
        | 24uy,9 -> BitConverter.Int64BitsToDouble(Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt64(data,1))).ToString("0.################",ci)
        | (5uy | 6uy),5 ->
            let n = if data[0]=5uy then decimal (i32()) else decimal (uint32 (i32()))
            (n / factor m).ToString("0.################",ci)
        | _ -> invalidOp "类型或长度不匹配"

    // Validate a complete replacement, then commit only if encoding it gives the original wire value.
    let assign (meter:Meter) (m:Mapping) (data:byte[]) =
        try
            match meter.Find m.Source with
            | Some r when Array.tryItem m.Field r.Types=Some m.Kind ->
                let value = decode m data
                let next = Values.normalize {r with Values=Array.updateAt m.Field value r.Values}
                if encode m next.Values[m.Field]<>data then 12uy
                else meter.Set next;0uy
            | _ -> 4uy
        with
        | :? InvalidOperationException | :? IndexOutOfRangeException | :? OverflowException | :? FormatException -> 12uy

    let writeTarget (meter:Meter) level cls name attr =
        match all meter |> Array.tryFind (fun m -> m.Ln=name && m.Class=cls) with
        | None -> Error 4uy
        | Some m when not (canWrite meter level m attr) -> Error 3uy
        | Some m when Result.isError (resolve meter m) -> Error 4uy
        | Some m -> Ok m

    let write (meter:Meter) level cls name attr data =
        meter.WithLock(fun () ->
            match writeTarget meter level cls name attr with
            | Error code -> code
            | Ok _ when cls=8 ->
                try meter.Calibrate (MeterClock.decode data);0uy
                with :? ArgumentException | :? InvalidOperationException -> 12uy
            | Ok m -> assign meter m data)

    let private custom (meter:Meter) (op:Operation) (param:byte[]) =
        let ci = Globalization.CultureInfo.InvariantCulture
        let i32 () = Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(param,2))
        let value =
            match op.Parameter with
            | "固定值" when param=[|0uy|] || param=hex "010F00" -> op.Constant
            | "Int32" when param.Length=6 && param[..1]=hex "0105" -> string (i32())
            | "Float32" when param.Length=6 && param[..1]=hex "0117" ->
                BitConverter.Int32BitsToSingle(i32()).ToString("R",ci)
            | "Octets" when param.Length>=3 ->
                let bytes = param[param.Length-Values.size op.Kind..]
                if param<>Array.append [|1uy|] (tlv 9uy bytes) then invalidOp "参数错误"
                Convert.ToHexString bytes
            | _ -> invalidOp "参数错误"
        let r = (meter.Find op.Source).Value
        let next = Values.normalize {r with Values=Array.updateAt op.Field value r.Values}
        if op.Kind="Float32" && op.Parameter="Int32" && double (Single.Parse(value,ci))<>double (i32()) then 12uy
        else meter.Set next;0uy

    let action (meter:Meter) level cls name number param =
        meter.WithLock(fun () ->
            match objects meter |> Array.tryFind (fun m -> m.Ln=name && m.Class=cls) with
            | None -> 4uy
            | Some m ->
                match methods meter m |> Array.tryFind (fun op -> op.Number=number) with
                | None -> 4uy
                | Some op when not (Access.allowed level op.Minimum) -> 3uy
                | Some op ->
                    try
                        if cls=8 then
                            match meter.Clock,param with
                            | Ok dt,[|1uy;16uy;hi;lo|] ->
                                let delta = int16 (int hi*256+int lo)
                                meter.Calibrate (dt.AddSeconds(float delta))
                                0uy
                            | _ -> 12uy
                        elif cls=3 && number=1 then
                            if param=[|0uy|] || param=hex "010F00" then assign meter m (encode m "0") else 12uy
                        else custom meter op param
                    with
                    | :? InvalidOperationException | :? OverflowException | :? FormatException -> 12uy)
