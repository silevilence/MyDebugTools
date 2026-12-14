namespace MyDebugTools.Devices.Meter

open System
open System.Globalization

[<CLIMutable>]
type Reading = { Id:string; Name:string; Types:string[]; Values:string[] }

module Values =
    let choices = [|"BCD4.2";"BCD2.1";"BCD3.3";"BCD3.4";"SBCD3.4";"SBCD2.3";"BCD2.2";"BCD3.0";"BCD4.0"
                    "UInt8";"Int8";"UInt16";"Int16";"UInt32";"Int32";"Float32";"Hex1";"Hex2";"Hex4"|]

    let private ci = CultureInfo.InvariantCulture
    let private bcd (kind:string) =
        let signed = kind.StartsWith("S",StringComparison.Ordinal)
        let prefix = if signed then "SBCD" else "BCD"
        if kind.StartsWith(prefix,StringComparison.Ordinal) then
            match kind.Substring(prefix.Length).Split('.') with
            | [|width;scale|] ->
                match Int32.TryParse width,Int32.TryParse scale with
                | (true,w),(true,s) when w>=1 && w<=8 && s>=0 && s<=2*w -> Some(w,s,signed)
                | _ -> invalidOp "BCD 长度为 1 至 8 字节，每字节可存 2 位数字。小数位数不能超过总位数。"
            | _ -> invalidOp "请按 BCD4.2 这样的格式填写。4 表示字节数，2 表示小数位数。"
        else None

    let size kind =
        match kind with
        | "UInt8" | "Int8" -> 1
        | "UInt16" | "Int16" -> 2
        | "UInt32" | "Int32" | "Float32" -> 4
        | _ ->
            if String.IsNullOrEmpty kind then invalidOp "请选择字段类型"
            match bcd kind with
            | Some(w,_,_) -> w
            | None when kind.StartsWith("Hex",StringComparison.Ordinal) ->
                match Int32.TryParse(kind.Substring 3) with
                | true,w when w>=1 && w<=188 -> w
                | _ -> invalidOp "请在 Hex 后填写 1 至 188 的字节数。例如 Hex6 表示 6 字节。"
            | _ -> invalidOp $"不支持字段类型“{kind}”。请从列表中选择，或填写 BCD4.2、Hex6 等自定义类型。"

    let zero kind =
        let w = size kind
        if kind.StartsWith("Hex",StringComparison.Ordinal) then String('0',w*2) else "0"

    // Work in display order for BCD and native order for binary numbers.
    let private order little kind bytes =
        let reverse =
            match kind with
            | "Int8" | "UInt8" | "UInt16" | "Int16" | "UInt32" | "Int32" | "Float32" -> little<>BitConverter.IsLittleEndian
            | _ -> little && (bcd kind).IsSome
        if reverse then Array.rev bytes else bytes

    let private encodeOne little kind (text:string) =
        let w = size kind
        let t = (string text).Trim()
        let invalid () =
            let requirement =
                match kind with
                | "UInt8" -> "0 至 255 的整数"
                | "Int8" -> "-128 至 127 的整数"
                | "UInt16" -> "0 至 65535 的整数"
                | "Int16" -> "-32768 至 32767 的整数"
                | "UInt32" -> "0 至 4294967295 的整数"
                | "Int32" -> "-2147483648 至 2147483647 的整数"
                | "Float32" -> "有效的单精度数值，例如 23.5"
                | _ ->
                    match bcd kind with
                    | None -> $"{2*w} 位十六进制数，不要加空格"
                    | Some(_,scale,signed) ->
                        let digits = (if signed then "7" else "9") + String('9',2*w-1)
                        let maximum =
                            if scale=0 then digits
                            elif scale=digits.Length then "0."+digits
                            else digits.Insert(digits.Length-scale,".")
                        let minimum = if signed then "-"+maximum else "0"
                        let precision = if scale=0 then "整数" else $"数，最多 {scale} 位小数"
                        $"{minimum} 至 {maximum} 的{precision}"
            let value = if t="" then "未填写模拟值" else $"“{t}”不符合 {kind} 格式"
            invalidOp $"{value}。请输入 {requirement}。"
        let bytes =
            try
                match kind with
                | "UInt8" -> [|Byte.Parse(t,ci)|]
                | "Int8" -> [|byte (SByte.Parse(t,ci))|]
                | "UInt16" -> BitConverter.GetBytes(UInt16.Parse(t,ci))
                | "Int16" -> BitConverter.GetBytes(Int16.Parse(t,ci))
                | "UInt32" -> BitConverter.GetBytes(UInt32.Parse(t,ci))
                | "Int32" -> BitConverter.GetBytes(Int32.Parse(t,ci))
                | "Float32" ->
                    let n = Single.Parse(t,NumberStyles.Float,ci)
                    if not (Single.IsFinite n) then invalid()
                    BitConverter.GetBytes n
                | _ ->
                    match bcd kind with
                    | None ->
                        if t.Length<>2*w then invalid()
                        Convert.FromHexString t
                    | Some(_,scale,signed) ->
                        let negative = t.StartsWith("-",StringComparison.Ordinal)
                        let parts = (if negative then t.Substring 1 else t).Split('.')
                        let frac = if parts.Length=2 then parts[1] else ""
                        if (negative && not signed) || parts.Length>2 || parts[0]="" || frac.Length>scale ||
                           not (Seq.forall Char.IsAsciiDigit (parts[0]+frac)) then invalid()
                        let digits = (parts[0]+frac.PadRight(scale,'0')).TrimStart('0').PadLeft(w*2,'0')
                        if digits.Length>2*w || (signed && digits[0]>'7') then invalid()
                        let data = Convert.FromHexString digits
                        if negative then data[0] <- data[0] ||| 0x80uy
                        data
            with
            | :? FormatException | :? OverflowException -> invalid()
        order little kind bytes

    let private decodeOne little kind data =
        let bytes = order little kind data
        match kind with
        | "UInt8" -> string bytes[0]
        | "Int8" -> string (sbyte bytes[0])
        | "UInt16" -> string (BitConverter.ToUInt16(bytes,0))
        | "Int16" -> string (BitConverter.ToInt16(bytes,0))
        | "UInt32" -> string (BitConverter.ToUInt32(bytes,0))
        | "Int32" -> string (BitConverter.ToInt32(bytes,0))
        | "Float32" ->
            let n = BitConverter.ToSingle(bytes,0)
            if not (Single.IsFinite n) then invalidOp "Float32 必须是有限数"
            n.ToString("R",ci)
        | _ ->
            match bcd kind with
            | None -> Convert.ToHexString bytes
            | Some(_,scale,signed) ->
                let negative = signed && bytes[0]>=128uy
                if negative then bytes[0] <- bytes[0] &&& 127uy
                let digits = Convert.ToHexString bytes
                if not (Seq.forall Char.IsAsciiDigit digits) then invalidOp $"{kind} 含非法 BCD 数字"
                let pos = digits.Length-scale
                let whole = digits[..pos-1].TrimStart('0').PadLeft(1,'0')
                (if negative then "-" else "") + whole + (if scale=0 then "" else "."+digits[pos..])

    let encode little (r:Reading) =
        if isNull r.Types || isNull r.Values || r.Types.Length=0 || r.Types.Length<>r.Values.Length then
            invalidOp "请至少添加一个字段，并为每个字段填写一个值。"
        if r.Types.Length>188 || Array.sumBy size r.Types>188 then invalidOp "同一标识下的字段合计不能超过 188 字节。"
        r.Types |> Array.mapi (fun i kind ->
            try encodeOne little kind r.Values[i]
            with :? InvalidOperationException as e when r.Types.Length>1 -> invalidOp $"请检查字段 {i+1}。{e.Message}")
        |> Array.concat

    let decode little types (data:byte[]) =
        let expected = Array.sumBy size types
        if expected<>data.Length then invalidOp $"该标识需要 {expected} 字节，实际收到 {data.Length} 字节。"
        let mutable pos = 0
        types |> Array.map (fun kind ->
            let start = pos
            pos <- pos+size kind
            decodeOne little kind data[start..pos-1])

    let numeric (r:Reading) index =
        if r.Types[index].StartsWith("Hex",StringComparison.Ordinal) then None
        else Some(Double.Parse(r.Values[index],ci))

    let identifier (text:string) =
        let id = (string text).Trim().ToUpperInvariant()
        if id.Length<>8 || not (Seq.forall Char.IsAsciiHexDigit id) then invalidOp "请输入 8 位十六进制数据标识，例如 00000000。"
        id

    let catalog =
        let entry id name types = {Id=id;Name=name;Types=types;Values=Array.map zero types}
        let single id name kind = entry id name [|kind|]
        let phases = [|"总";"A 相";"B 相";"C 相"|]
        let rates = [|"总";"费率 1";"费率 2";"费率 3";"费率 4"|]
        [|
            for group,name in Array.indexed [|"组合有功";"正向有功";"反向有功";"组合无功 1";"组合无功 2"|] do
                for i,rate in Array.indexed rates do
                    single $"000{group}0{i}00" $"当前{name}{rate}电能" "BCD4.2"
                entry $"000{group}FF00" $"当前{name}电能数据块" (Array.create 5 "BCD4.2")
            for group,label,kind in [1,"电压","BCD2.1";2,"电流","BCD3.3";3,"有功功率","SBCD3.4"
                                     4,"无功功率","SBCD3.4";5,"视在功率","BCD3.4";6,"功率因数","SBCD2.3"] do
                let first = if group<=2 then 1 else 0
                for i in first..3 do single $"020{group}0{i}00" (phases[i]+label) kind
                entry $"020{group}FF00" (label+"数据块") (Array.create (4-first) kind)
            single "02800002" "电网频率" "BCD2.2"
            single "04000101" "日期及周次" "BCD4.0"
            single "04000102" "时间" "BCD3.0"
        |]
    let standard id = Array.tryFind (fun r -> r.Id=id) catalog

    let normalize (r:Reading) =
        if isNull(box r) || isNull r.Name then invalidOp "缺少标识或名称。没有自定义名称时，请将 Name 设为空字符串。"
        let id = identifier r.Id
        let name =
            if String.IsNullOrWhiteSpace r.Name then standard id |> Option.map _.Name |> Option.defaultValue id
            else r.Name.Trim()
        let values = encode true r |> decode true r.Types
        {Id=id;Name=name;Types=Array.copy r.Types;Values=values}
