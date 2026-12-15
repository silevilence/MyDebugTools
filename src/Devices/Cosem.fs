namespace MyDebugTools.Devices.Meter

open System
open Wire

module Cosem =
    let serial = Obis.serial
    let energy = "1.0.1.8.0.255"
    let ln (data:byte[]) = data |> Array.map string |> String.concat "."
    let logical (m:Mapping) = m.Ln.Split('.') |> Array.map Byte.Parse |> tlv 9uy
    let common m = Obis.common |> Array.contains m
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
            let raw = Decimal.Parse(v,Globalization.NumberStyles.Float,ci)*factor m
            if Decimal.Truncate raw<>raw then invalidOp "调整倍率以保留小数精度"
            if m.Kind="UInt32" then Array.append [|6uy|] (intBytes (int (uint32 raw)))
            else Array.append [|5uy|] (intBytes (int raw))
    let resolve (meter:Meter) (m:Mapping) =
        if m.Source="" then Ok ""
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
            | Error _ when common m && (meter.Find m.Source).IsNone -> None
            | Error msg -> Some $"{m.Ln}   {m.Label}   {m.Source} / 字段 {m.Field+1}   失效 · {msg}"
            | Ok _ when m.Class=15 -> Some $"{m.Ln}   当前关联 · Association LN"
            | Ok _ when m.Source="" -> Some $"{m.Ln}   表号 · Data   {meter.Options.Address}"
            | Ok v ->
                let unit = Obis.unitName m.Unit
                let kind = if m.Class=1 then "Data" else $"Register · ×10^{m.Scale} {unit}"
                Some $"{m.Ln}   {m.Label}   {m.Source} / 字段 {m.Field+1}   {v}   {m.Kind} → {kind}")
        |> String.concat Environment.NewLine

    let attributes m = if m.Class=3 then [1;2;3] else [1;2]
    let sequence (entries:byte[][]) = Array.concat [[|1uy|];size entries.Length;Array.concat entries]
    let canRead (meter:Meter) level m attr =
        Access.threshold meter.Options.Iec.Rules m.Ln attr |> Access.allowed level
    let directory meter level =
        objects meter
        |> Array.filter (fun m -> attributes m |> List.exists (canRead meter level m))
        |> Array.map (fun m ->
            let attrs =
                attributes m |> List.map (fun a -> [|2uy;3uy;15uy;byte a;22uy;(if canRead meter level m a then 1uy else 0uy);0uy|]) |> List.toArray
            Array.concat [hex "020412";word m.Class;hex "1100";logical m;hex "0202";sequence attrs;hex "0100"])
        |> sequence

    let read (meter:Meter) level cls name attr =
        match objects meter |> Array.tryFind (fun m -> m.Ln=name && m.Class=cls) with
        | None -> Error 4uy
        | Some m when not (canRead meter level m attr) -> Error 3uy
        | Some m ->
            match attr with
            | 1 -> Ok (logical m)
            | 2 when cls=15 -> Ok (directory meter level)
            | 2 when name=serial -> Ok (tlv 10uy (Text.Encoding.ASCII.GetBytes meter.Options.Address))
            | 2 ->
                match resolve meter m with
                | Error _ -> Error 4uy
                | Ok v -> Ok (encode m v)
            | 3 when cls=3 -> Ok [|2uy;2uy;15uy;byte m.Scale;22uy;byte m.Unit|]
            | _ -> Error 3uy
