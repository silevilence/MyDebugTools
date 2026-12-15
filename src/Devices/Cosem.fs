namespace MyDebugTools.Devices.Meter

open System
open Wire

module Cosem =
    let serial = Obis.serial
    let energy = "1.0.1.8.0.255"
    let ln (data:byte[]) = data |> Array.map string |> String.concat "."
    let logical (m:Mapping) = m.Ln.Split('.') |> Array.map Byte.Parse |> tlv 9uy
    let resolve (meter:Meter) (m:Mapping) =
        if m.Source="" then Ok ""
        else
            match meter.Find m.Source with
            | Some r when r.Types=[|m.Kind|] -> Ok r.Values[m.Field]
            | Some _ -> Error "字段类型不匹配"
            | None -> Error "缺少源标识"
    let objects (meter:Meter) =
        Obis.common |> Array.filter (fun m -> resolve meter m |> Result.isOk)
    let describe (meter:Meter) =
        objects meter |> Array.map (fun m ->
            if m.Class=15 then $"{m.Ln}   当前关联 · Association LN"
            elif m.Source="" then $"{m.Ln}   表号 · Data   {meter.Options.Address}"
            else
                let v = resolve meter m |> Result.defaultValue "失效"
                let unit = Obis.unitName m.Unit
                $"{m.Ln}   {m.Label}   {m.Source} / 字段 {m.Field+1}   {v}   {m.Kind} → Register · ×10^{m.Scale} {unit}")
        |> String.concat Environment.NewLine

    let attributes m = if m.Class=3 then [1;2;3] else [1;2]
    let sequence (entries:byte[][]) = Array.concat [[|1uy|];size entries.Length;Array.concat entries]
    let directory meter =
        objects meter |> Array.map (fun m ->
            let attrs =
                attributes m |> List.map (fun a -> [|2uy;3uy;15uy;byte a;22uy;1uy;0uy|]) |> List.toArray
            Array.concat [hex "020412";word m.Class;hex "1100";logical m;hex "0202";sequence attrs;hex "0100"])
        |> sequence

    let read (meter:Meter) cls name attr =
        match objects meter |> Array.tryFind (fun m -> m.Ln=name && m.Class=cls) with
        | None -> Error 4uy
        | Some m ->
            match attr with
            | 1 -> Ok (logical m)
            | 2 when cls=15 -> Ok (directory meter)
            | 2 when name=serial -> Ok (tlv 10uy (Text.Encoding.ASCII.GetBytes meter.Options.Address))
            | 2 ->
                match resolve meter m with
                | Error _ -> Error 4uy
                | Ok v -> Ok (Array.append [|5uy|] (intBytes (Int32.Parse(v.Replace(".","")))))
            | 3 when cls=3 -> Ok [|2uy;2uy;15uy;byte m.Scale;22uy;byte m.Unit|]
            | _ -> Error 3uy
