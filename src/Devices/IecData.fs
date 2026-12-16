namespace MyDebugTools.Devices.Analysis

open System
open System.Xml.Linq
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open MyDebugTools.Devices.Meter.Wire

module internal IecData =
    let node name = XElement(XName.Get name)
    let attr (x:XElement) name (v:obj) = x.SetAttributeValue(XName.Get name,v)
    let span (x:XElement) pos size =
        if pos>=0 && size>0 then
            attr x "Offset" pos
            attr x "Length" size
        x
    let child (parent:XElement) name pos size (v:obj) =
        let x = span (node name) pos size
        x.SetValue v
        parent.Add x
        x
    let field parent name pos size value = child parent name pos size value |> ignore
    let check ok reason = if not ok then invalidOp reason
    let require (data:byte[]) pos size =
        check (pos>=0 && pos<=data.Length-size) $"偏移 {pos} 需要 {size} 字节，剩余 {max 0 (data.Length-pos)}"
    let exact (data:byte[]) finish =
        check (data.Length=finish) $"应用层期望 {finish} 字节，实收 {data.Length}"
    let hexByte (value:byte) = value.ToString("X2")


    let meaning (x:XElement) text = attr x "Meaning" text

    // Conformance is a 24-bit ASN.1 bit string. Bit zero is the MSB of the first octet.
    let private capabilities = [|
        "ReservedZero","保留位 0"; "GeneralProtection","通用保护"
        "GeneralBlockTransfer","通用分块传输"; "Read","读取（短名）"
        "Write","写入（短名）"; "UnconfirmedWrite","无确认写入"
        "DeltaValueEncoding","差值编码"; "ReservedSeven","保留位 7"
        "Attribute0SupportedWithSet","写入全部属性（属性 0）"; "PriorityMgmtSupported","优先级管理"
        "Attribute0SupportedWithGet","读取全部属性（属性 0）"; "BlockTransferWithGetOrRead","分块读取"
        "BlockTransferWithSetOrWrite","分块写入"; "BlockTransferWithAction","分块执行方法"
        "MultipleReferences","多项引用"; "InformationReport","信息报告"
        "DataNotification","数据通知"; "Access","组合访问"
        "ParameterizedAccess","参数化访问"; "Get","读取属性（GET）"
        "Set","写入属性（SET）"; "SelectiveAccess","选择性访问"
        "EventNotification","事件通知"; "Action","执行方法（ACTION）" |]

    let initiate parent offset request (data:byte[]) =
        let expected = if request then 1uy else 8uy
        check (data.Length>0 && data[0]=expected) $"协商数据类型应为 {expected:X2}"
        let x = span (node (if request then "InitiateRequest" else "InitiateResponse")) offset data.Length
        field x "InitiateType" offset 1 (if request then "发起协商" else "协商应答")
        let mutable p = 1
        let flag name =
            require data p 1
            let present = data[p]<>0uy
            field x name (offset+p) 1 present
            p <- p+1
            present
        if request then
            if flag "DedicatedKeyPresent" then
                let n,start = AttributeRequest.length data p
                require data start n
                field x "DedicatedKey" (offset+p) (start+n-p) "••••"
                p <- start+n
            if flag "ResponseAllowedPresent" then flag "ResponseAllowed" |> ignore
        if flag "QualityOfServicePresent" then
            require data p 1
            field x "QualityOfService" (offset+p) 1 (sbyte data[p])
            p <- p+1
        require data p 2
        field x "DlmsVersion" (offset+p) 1 data[p]
        p <- p+1
        check (data[p]=0x5Fuy) "缺少协商能力标记"
        let tagSize = if p+1<data.Length && data[p+1]=0x1Fuy then 2 else 1
        field x "ConformanceTag" (offset+p) tagSize (Convert.ToHexString data[p..p+tagSize-1])
        p <- p+tagSize
        require data p 7
        check (data[p]=4uy && data[p+1]=0uy) "协商能力应包含 24 个有效位"
        field x "ConformanceLength" (offset+p) 1 data[p]
        field x "UnusedBits" (offset+p+1) 1 data[p+1]
        p <- p+2
        let bits = span (node (if request then "ProposedConformance" else "NegotiatedConformance")) (offset+p) 3
        attr bits "Raw" (Convert.ToHexString data[p..p+2])
        for i in 0..capabilities.Length-1 do
            let name,label = capabilities[i]
            let at = p+i/8
            let enabled = int data[at] &&& (0x80 >>> (i%8)) <> 0
            let bit = span (node "ConformanceBit") (offset+at) 1
            attr bit "Bit" i
            attr bit "Name" name
            attr bit "Enabled" enabled
            meaning bit label
            bits.Add bit
        x.Add bits
        p <- p+3
        field x "MaxPduSize" (offset+p) 2 (u16 data p)
        p <- p+2
        if not request then
            require data p 2
            let vaa = u16 data p
            let v = child x "VaaName" (offset+p) 2 vaa
            if vaa=7 then meaning v "逻辑名引用（LN）"
            elif vaa=0xFA00 then meaning v "短名引用（SN）"
            p <- p+2
        exact data p
        (parent:XElement).Add x

    // Date, time and date-time have fixed widths. Preserve unspecified components.
    let calendar kind (b:byte[]) =
        let part (v:byte) low high =
            if v=255uy then "**"
            else
                check (v>=low && v<=high) "日期时间分量越界"
                v.ToString("D2")
        let date () =
            let year = u16 b 0
            check (year=65535 || year>=1 && year<=9999) "年份越界"
            let y = if year=65535 then "****" else year.ToString("D4")
            let month =
                match b[2] with
                | 254uy -> "夏令时开始月" | 253uy -> "夏令时结束月" | v -> part v 1uy 12uy
            let day =
                match b[3] with
                | 254uy -> "月末" | 253uy -> "月末前一天"
                | v ->
                    let limit =
                        if b[2]>12uy then 31
                        else DateTime.DaysInMonth((if year=65535 then 2000 else year),int b[2])
                    part v 1uy (byte limit)
            check (b[4]=255uy || b[4]>=1uy && b[4]<=7uy) "星期越界"
            $"{y}-{month}-{day}"
        let time i =
            let hour = part b[i] 0uy 23uy
            let minute = part b[i+1] 0uy 59uy
            let second = part b[i+2] 0uy 59uy
            let fraction =
                if b[i+3]=255uy || b[i+3]=0uy then ""
                else "."+part b[i+3] 0uy 99uy
            $"{hour}:{minute}:{second}{fraction}"
        match kind with
        | 26uy -> date()
        | 27uy -> time 0
        | _ ->
            let deviation = int (int16 (u16 b 9))
            let zone =
                if deviation= -32768 then ""
                else
                    check (abs deviation<=720) "时间偏差越界"
                    let sign = if deviation>0 then "-" else "+"
                    let h,m = abs deviation/60,abs deviation%60
                    $" UTC{sign}{h:D2}:{m:D2}"
            let status = if b[11]=0uy then "" else $" · 时钟状态 {b[11]:X2}"
            date()+" "+time 5+zone+status

    let octetMeaning (b:byte[]) =
        if b.Length>0 && Array.forall (fun v -> v>=32uy && v<=126uy) b then
            Some ("ASCII · "+Text.Encoding.ASCII.GetString b)
        elif (b.Length=12 || b.Length=5) && u16 b 0>=1 && u16 b 0<=9999 then
            // An octet string is not necessarily a clock. Reject implausible dates without
            // turning a valid opaque value into a frame error.
            try
                let kind = if b.Length=12 then 25uy else 26uy
                Some ("按日期时间解读 · "+calendar kind b)
            with :? InvalidOperationException -> None
        else None
