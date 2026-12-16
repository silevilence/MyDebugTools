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
        let operation = if fn=17 then "读数据" else "未知功能"
        let bits = Convert.ToString(fn,2).PadLeft(5,'0')
        add "控制域" 8 1 $"D7={bit 7} · {direction}\nD6={bit 6} · {flag}\nD5={bit 5} · {more}\nD4–D0={bits} · {operation}"
        let data = Dlt645.dataBytes frame
        let n = data.Length
        add "长度域" 9 1 $"声明 {frame[9]} 字节，实际 {n} 字节"
        if n>0 then add "数据域" 10 n ("减 33H → "+hex data)
        if c=17 && n>=4 then
            let id = Dlt645.identifier data
            let name = Values.standard id |> Option.map _.Name |> Option.defaultValue "未知标识"
            add "  数据标识" 10 4 $"{id} · {name}"
        else issue 8 1 "尚未识别的指令"
        let cs = n+10
        let expected = Dlt645.checksum frame cs
        let valid = expected=frame[cs] && frame[cs+1]=0x16uy
        let check = if valid then "校验成功" else "帧错误"
        add "校验码" cs 1 $"计算 {expected:X2} · {check}"
        add "结束符" (cs+1) 1 "应为 16H"
        if expected<>frame[cs] then issue cs 1 $"CS 期望 {expected:X2}，实收 {frame[cs]:X2}"
        if frame[cs+1]<>0x16uy then issue (cs+1) 1 $"结束符期望 16，实收 {frame[cs+1]:X2}"
        let status = if not valid then ParseStatus.Error elif problems.Count>0 then ParseStatus.Partial else ParseStatus.Success
        ParseStep.Frame {
            Length=frame.Length+prefix;Status=status;Direction=direction;Summary = $"{operation} · {address} · {check}"
            Fields=List.ofSeq fields;Xml=None;Problems=List.ofSeq problems;Sensitive=false }

    let private parse (input:ParseInput) =
        let rest = input.Bytes.Slice input.Offset
        let mutable start = 0
        while start<min 4 rest.Length && rest.Span[start]=0xFEuy do start <- start+1
        match Dlt645.frameSize (rest.Slice start) with
        | ValueSome 0 -> ParseStep.Unknown
        | ValueSome n ->
            let total = start+n
            if total<=rest.Length && rest.Span[total-1]=0x16uy then describe start (rest.Slice(start,n).ToArray())
            else
                let reliable i =
                    match Dlt645.frameSize (rest.Slice i) with
                    | ValueSome m when m>0 && i+m<=rest.Length && rest.Span[i+m-1]=0x16uy ->
                        Dlt645.checksum (rest.Slice(i,m).ToArray()) (m-2)=rest.Span[i+m-2]
                    | _ -> false
                match Seq.tryFind reliable (seq {start+10..min (rest.Length-12) (start+267)}) with
                | Some i -> ParseStep.Frame(fragment i ParseStatus.Error $"长度或结束符错误，声明总长 {total}，实际 {i} 字节")
                | None when total<=rest.Length -> describe start (rest.Slice(start,n).ToArray())
                | None -> ParseStep.NeedMore $"声明总长 {total}，实际 {rest.Length} 字节"
        | _ -> ParseStep.NeedMore "缺少完整的 645 帧头"

    let parser = definition Dlt645.definition.Id Dlt645.definition.Title false (fun _ -> parse)
