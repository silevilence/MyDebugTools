namespace MyDebugTools.Devices.Analysis

open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open IecData
open ApplicationXml

module ReadIec =
    let private beginWrapper options =
        let session = Conversation(options)
        fun (input:ParseInput) ->
            let rest = input.Bytes.Slice input.Offset
            match Wire.wrapperHeader rest with
            | ValueSome None -> session.Reset(); ParseStep.Unknown
            | ValueNone -> ParseStep.NeedMore "Wrapper 帧头需要 8 字节"
            | ValueSome (Some (src,dst,n)) when rest.Length<n+8 ->
                ParseStep.NeedMore $"Wrapper 载荷声明 {n} 字节，实收 {rest.Length-8}"
            | ValueSome (Some (src,dst,n)) ->
                let raw = rest.Slice(0,n+8).ToArray()
                let doc = Document("Wrapper",raw)
                doc.Field "版本" "Version" 0 2 1
                doc.Field "源端口" "SourcePort" 2 2 src
                doc.Field "目的端口" "DestinationPort" 4 2 dst
                doc.Field "载荷长度" "PayloadLength" 6 2 n
                if n=0 then doc.Issue ParseStatus.Error 6 2 "载荷不能为空"
                else doc.Application session input.Number src dst 8 raw[8..]
                doc.Finish()

    let wrapper = {Analysis.definition "iec47" "IEC 62056-47（Wrapper）" true beginWrapper with Options=suiteOptions}

    let private controlType c =
        match c &&& 0xEF with
        | 0x83 -> "SNRM"
        | 0x63 -> "UA"
        | 0x43 -> "DISC"
        | 0x0F -> "DM"
        | 0x87 -> "FRMR"
        | n when n &&& 1=0 -> "I"
        | n when n &&& 3=1 -> [|"RR";"RNR";"REJ";"SREJ"|][(n >>> 2) &&& 3]
        | _ -> "U"

    let private linkParameters (doc:Document) offset (info:byte[]) =
        if info.Length<3 || info[..1]<>[|0x81uy;0x80uy|] || int info[2]<>info.Length-3 then
            doc.Field "协商参数" "Parameters" offset info.Length "未识别的参数格式"
            doc.Issue ParseStatus.Partial offset info.Length "HDLC 协商参数格式或长度异常"
        else
            doc.Field "协商参数头" "ParameterHeader" offset 3 $"{info[2]} 字节"
            let mutable p = 3
            while p<info.Length do
                require info p 2
                let n = int info[p+1]
                require info (p+2) n
                check (n>=1 && n<=4) "HDLC 协商参数宽度异常"
                let value = info[p+2..p+1+n] |> Array.fold (fun acc b -> acc*256u+uint32 b) 0u
                let name,tag,unit =
                    match info[p] with
                    | 5uy -> "发送信息域上限","MaxInfoTx"," 字节"
                    | 6uy -> "接收信息域上限","MaxInfoRx"," 字节"
                    | 7uy -> "发送窗口","WindowTx"," 帧"
                    | 8uy -> "接收窗口","WindowRx"," 帧"
                    | other -> "未知参数","Tag"+hexByte other,""
                doc.Field name tag (offset+p) (2+n) (string value+unit)
                p <- p+2+n

    let private beginHdlc options =
        let session = Conversation(options)
        let parts = ResizeArray<int*byte[]>()
        let mutable expected = None
        let reset () =
            parts.Clear()
            expected <- None
            session.Reset()
        let information (doc:Document) number (h:Hdlc.Header) sequence =
            let info = h.Info
            let p = h.ControlAt+3
            let src,dst = h.Source,h.Destination
            let llc = info[..2]=Wire.hex "E6E600" || info[..2]=Wire.hex "E6E700"
            let next = Some(src,dst,(sequence+1)%8)
            if llc then doc.Field "LLC" "LLC" p 3 (Analysis.hex info[..2])
            if llc && not h.Segmented && info.Length>3 then
                if expected.IsSome then reset()
                doc.Application session number src dst (p+3) info[3..]
            else
                doc.Sensitive <- true
                doc.Summary <- "HDLC 链路分段"
                let skip = if llc then 3 else 0
                let part = info[skip..]
                let start = llc && expected.IsNone
                let follows = not llc && expected=Some(src,dst,sequence)
                if part.Length>0 then
                    let description = if (start && part[0]=0x60uy) || not (start || follows) ||
                                         (follows && (snd parts[0])[0]=0x60uy) then "••••" else Analysis.hex part
                    doc.Segment (p+skip) part.Length description
                if part.Length=0 || not (start || follows) then
                    reset()
                    doc.Issue ParseStatus.Partial h.ControlAt 1 "缺少 LLC、缺段、重复或发送序号不连续"
                else
                    parts.Add(number,part)
                    if h.Segmented then
                        expected <- next
                        doc.Issue ParseStatus.Partial (p+skip) part.Length "等待后续 HDLC 分段"
                    else
                        let sources = parts |> Seq.map fst |> Seq.toArray
                        doc.Assembled session src dst p part.Length sources (parts |> Seq.map snd |> Array.concat)
                        expected <- None
                        parts.Clear()
        fun (input:ParseInput) ->
            let rest = input.Bytes.Slice input.Offset
            match Hdlc.frameLength rest with
            | ValueNone -> ParseStep.NeedMore "HDLC 帧头不完整"
            | ValueSome n when n < 9 -> reset(); ParseStep.Unknown
            | ValueSome n when n > rest.Length -> ParseStep.NeedMore $"HDLC 需要 {n} 字节，实收 {rest.Length}"
            | ValueSome n when rest.Span[n-1]<>126uy -> reset(); ParseStep.Unknown
            | ValueSome n ->
                let raw = rest.Slice(0,n).ToArray()
                let doc = Document("HDLC",raw)
                doc.Field "格式域" "FrameLength" 1 2 (n-2)
                try
                    let h = Hdlc.header raw
                    let at = h.ControlAt
                    let c = int raw[at]
                    let kind = controlType c
                    let info = h.Info
                    let p = at+3
                    doc.Summary <- kind
                    if kind="SNRM" || kind="DISC" then doc.Direction <- "客户端请求"
                    elif kind="UA" || kind="DM" then doc.Direction <- "服务端应答"
                    doc.Field "分段标志" "Segmented" 1 1 h.Segmented
                    doc.Field "目的地址" "Destination" 3 (h.SourceAt-3) h.Destination
                    doc.Field "源地址" "Source" h.SourceAt (at-h.SourceAt) h.Source
                    doc.Field "控制域" "Control" at 1 kind
                    doc.Field "轮询 / 终帧位" "PollFinal" at 1 ((c >>> 4) &&& 1)
                    if kind="I" then doc.Field "发送序号 N(S)" "NS" at 1 ((c >>> 1) &&& 7)
                    if c &&& 3<>3 then doc.Field "接收序号 N(R)" "NR" at 1 (c >>> 5)
                    let verify title pos expected =
                        let ok = raw[pos..pos+1]=expected
                        let check = if ok then "校验成功" else "校验失败"
                        doc.Field title title pos 2 $"计算 {Analysis.hex expected} · {check}"
                        if not ok then doc.Issue ParseStatus.Error pos 2 $"{title} 期望 {Analysis.hex expected}，实收 {Analysis.hex raw[pos..pos+1]}"
                        ok
                    let headerOk = info.Length=0 || verify "HCS" (at+1) h.Hcs
                    let actual = raw[n-3..n-2]
                    let valid = actual=h.Fcs && headerOk
                    if not valid then
                        reset()
                        doc.Sensitive <- info.Length>0
                        doc.Summary <- "校验失败"
                    elif kind="I" then
                        information doc input.Number h ((c >>> 1) &&& 7)
                    elif kind="SNRM" || kind="UA" || kind="DISC" then
                        reset()
                        if info.Length>0 then linkParameters doc p info
                    elif info.Length>0 then doc.Field "信息域" "Information" p info.Length (Analysis.hex info)
                    verify "FCS" (n-3) h.Fcs |> ignore
                with :? System.InvalidOperationException as e ->
                    reset()
                    doc.Issue ParseStatus.Error 3 (n-6) e.Message
                doc.Finish()

    let hdlc = {Analysis.definition "iec46" "IEC 62056-46（HDLC）" true beginHdlc with Options=suiteOptions}
