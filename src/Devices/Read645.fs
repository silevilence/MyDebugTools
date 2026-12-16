namespace MyDebugTools.Devices.Analysis

open System
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open Analysis

module Read645 =
    let private describe prefix (frame:byte[]) =
        let fields = ResizeArray<ParsedField>()
        let problems = ResizeArray<ParseProblem>()
        let issue at size message = problems.Add {At=prefix+at;Count=size;Message=message}
        let add name at size note =
            let raw = if at<0 then Array.create prefix 0xFEuy else frame[at..at+size-1]
            fields.Add {Name=name;Data=hex raw;Note=note;Start=prefix+at;Length=size}
        if prefix>0 then add "前导字节" -prefix prefix "FE 唤醒，不计入校验"
        add "起始符" 0 1 "68H 帧头"
        let address = frame |> Dlt645.address |> Array.rev |> Convert.ToHexString
        add "地址域" 1 6 ("表号 "+address)
        add "起始符" 7 1 "68H"
        let c = int frame[8]
        let bit n = (c >>> n) &&& 1
        let response = bit 7=1
        let direction = if response then "电表上行" else "主站下行"
        let flag = if not response then "请求帧固定 0" elif bit 6=1 then "异常应答" else "正常应答"
        let more = if bit 5=1 then "有后续帧" else "无后续帧"
        let fn = c &&& 31
        let operation =
            match fn with
            | 17 -> "读数据"
            | 19 -> "读通信地址"
            | 20 -> "写数据"
            | _ -> $"未知功能 {fn:X2}"
        let bits = Convert.ToString(fn,2).PadLeft(5,'0')
        add "控制域" 8 1 $"D7={bit 7} · {direction}\nD6={bit 6} · {flag}\nD5={bit 5} · {more}\nD4–D0={bits} · {operation}"
        let data = Dlt645.dataBytes frame
        let n = data.Length
        add "长度域" 9 1 $"声明 {frame[9]} 字节，实际 {n} 字节"
        let secret = not response && fn=20
        let mask name pos length note =
            fields.Add {Name=name;Start=prefix+pos;Length=length;Data="•• •• •• ••";Note=note}
        if n>0 then
            if secret then mask "数据域" 10 n "含口令，按子项还原"
            else add "数据域" 10 n ("减 33H → "+hex data)
        let lengthError expected = issue 9 1 $"数据域应为 {expected} 字节，实收 {n}"
        if not response && bit 6=1 then issue 8 1 "请求帧 D6 应为 0"
        match fn,response,bit 6 with
        | _,true,1 ->
            if n<>1 then lengthError "1"
            if n>0 then
                let errors =
                    ["其他错误";"无请求数据";"密码错误或未授权";"通信速率不能更改";"年时区数超";"日时段数超";"费率数超";"保留位"]
                    |> List.indexed |> List.choose (fun (i,name) -> if int data[0] &&& (1<<<i)<>0 then Some name else None)
                    |> String.concat "、"
                add "  异常应答" 10 1 $"ERR {data[0]:X2} · {errors}"
        | 19,true,_ ->
            if n=6 then add "  通信地址" 10 6 ("表号 "+Convert.ToHexString(Array.rev data))
            else lengthError "6"
        | 19,false,_ | 20,true,_ -> if n<>0 then lengthError "0"
        | 17,_,_ | 20,false,_ ->
            if n<4 then lengthError "至少 4"
            else
                let id = Dlt645.identifier data
                let item = Values.standard id
                let name = item |> Option.map _.Name |> Option.defaultValue "未知标识"
                add "  数据标识" 10 4 $"{id} · {name}"
                if item.IsNone then issue 10 4 $"未知标识 {id}，没有字段定义"
                if secret then
                    if n>4 then mask "  权限及密码" 14 (min 4 (n-4)) "已遮挡"
                    if n>=12 then add "  操作者代码" 18 4 ("还原 "+hex data[8..11])
                    if n<=12 then lengthError "至少 13"
                if fn=17 && not response then
                    if n>4 then add "  请求参数" 14 (n-4) (hex data[4..])
                else
                    let start = if secret then 12 else 4
                    match item with
                    | Some r when n>=start ->
                        let expected = Array.sumBy Values.size r.Types
                        if n-start<>expected then issue 9 1 $"值需要 {expected} 字节，实收 {n-start}"
                        let mutable pos = start
                        for index,kind in Array.indexed r.Types do
                            let width = Values.size kind
                            if pos+width<=n then
                                let value =
                                    try (Values.decode true [|kind|] data[pos..pos+width-1])[0]
                                    with :? InvalidOperationException as e -> issue (10+pos) width e.Message; "无法解码"
                                let title = if secret then "写入值" else "返回值"
                                add $"  {title} {index+1}" (10+pos) width $"{kind} · {value}"
                            pos <- pos+width
                    | _ when n>start -> add "  未解析值" (10+start) (n-start) (hex data[start..])
                    | _ -> ()
        | _ -> issue 8 1 operation
        let cs = n+10
        let expected = Dlt645.checksum frame cs
        let valid = expected=frame[cs] && frame[cs+1]=0x16uy && int frame[9]=n
        if int frame[9]<>n then issue 9 1 $"长度错误，声明 {frame[9]}，实际 {n} 字节"
        let check = if valid then "校验成功" else "帧错误"
        add "校验码" cs 1 $"计算 {expected:X2} · {check}"
        add "结束符" (cs+1) 1 "应为 16H"
        if expected<>frame[cs] then issue cs 1 $"CS 期望 {expected:X2}，实收 {frame[cs]:X2}"
        if frame[cs+1]<>0x16uy then issue (cs+1) 1 $"结束符期望 16，实收 {frame[cs+1]:X2}"
        let status = if not valid then ParseStatus.Error elif problems.Count>0 then ParseStatus.Partial else ParseStatus.Success
        ParseStep.Frame {
            Length=frame.Length+prefix;Status=status;Direction=direction
            Summary = operation + (if response then " · "+flag else "") + $" · {address} · {check}"
            Fields=List.ofSeq fields;Xml=None;Problems=List.ofSeq problems;Sensitive=secret }

    let private parse (input:ParseInput) =
        let rest = input.Bytes.Slice input.Offset
        let mutable start = 0
        while start<min 4 rest.Length && rest.Span[start]=0xFEuy do start <- start+1
        match Dlt645.frameSize (rest.Slice start) with
        | ValueSome 0 -> ParseStep.Unknown
        | ValueSome n ->
            let total = start+n
            if total<=rest.Length && rest.Span[total-1]=0x16uy &&
               Dlt645.checksum (rest.Slice(start,n).ToArray()) (n-2)=rest.Span[total-2] then
                describe start (rest.Slice(start,n).ToArray())
            else
                let reliable i =
                    match Dlt645.frameSize (rest.Slice i) with
                    | ValueSome m when m>0 && i+m<=rest.Length && rest.Span[i+m-1]=0x16uy ->
                        Dlt645.checksum (rest.Slice(i,m).ToArray()) (m-2)=rest.Span[i+m-2]
                    | _ -> false
                match Seq.tryFind reliable (seq {start+10..min (rest.Length-12) (start+267)}) with
                | Some i when i>=start+12 && i<=total && rest.Span[i-1]=0x16uy ->
                    describe start (rest.Slice(start,i-start).ToArray())
                | Some i when i<=total -> ParseStep.Frame(fragment i ParseStatus.Error $"长度或结束符错误，声明总长 {total}，实际 {i} 字节")
                | Some _ -> describe start (rest.Slice(start,n).ToArray())
                | None when total<=rest.Length -> describe start (rest.Slice(start,n).ToArray())
                | None -> ParseStep.NeedMore $"声明总长 {total}，实际 {rest.Length} 字节"
        | _ -> ParseStep.NeedMore "缺少完整的 645 帧头"

    let parser = definition Dlt645.definition.Id Dlt645.definition.Title false (fun _ -> parse)
