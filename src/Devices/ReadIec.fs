namespace MyDebugTools.Devices.Analysis

open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open ApplicationXml

module ReadIec =
    let private beginWrapper _ =
        let session = Conversation()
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

    let wrapper = Analysis.definition "iec47" "IEC 62056-47（Wrapper）" true beginWrapper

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

    let private beginHdlc _ =
        let session = Conversation()
        fun (input:ParseInput) ->
            let rest = input.Bytes.Slice input.Offset
            match Hdlc.frameLength rest with
            | ValueNone -> ParseStep.NeedMore "HDLC 帧头不完整"
            | ValueSome n when n < 9 -> session.Reset(); ParseStep.Unknown
            | ValueSome n when n > rest.Length -> ParseStep.NeedMore $"HDLC 需要 {n} 字节，实收 {rest.Length}"
            | ValueSome n when rest.Span[n-1]<>126uy -> session.Reset(); ParseStep.Unknown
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
                    field doc.Root "Segmented" 1 1 h.Segmented
                    doc.Field "目的地址" "Destination" 3 (h.SourceAt-3) h.Destination
                    doc.Field "源地址" "Source" h.SourceAt (at-h.SourceAt) h.Source
                    doc.Field "控制域" "Control" at 1 kind
                    if kind="I" then field doc.Root "NS" at 1 ((c >>> 1) &&& 7)
                    if c &&& 3<>3 then field doc.Root "NR" at 1 (c >>> 5)
                    let verify title pos expected =
                        let ok = raw[pos..pos+1]=expected
                        let check = if ok then "校验成功" else "校验失败"
                        doc.Field title title pos 2 $"计算 {Analysis.hex expected} · {check}"
                        if not ok then doc.Issue ParseStatus.Error pos 2 $"{title} 期望 {Analysis.hex expected}，实收 {Analysis.hex raw[pos..pos+1]}"
                        ok
                    let headerOk = info.Length=0 || verify "HCS" (at+1) h.Hcs
                    let valid = verify "FCS" (n-3) h.Fcs && headerOk
                    if not valid then
                        session.Reset()
                        doc.Sensitive <- info.Length>0
                        doc.Summary <- "校验失败"
                    elif kind="I" then
                        if info.Length>3 && (info[..2]=Wire.hex "E6E600" || info[..2]=Wire.hex "E6E700") && not h.Segmented then
                            doc.Field "LLC" "LLC" p 3 (Analysis.hex info[..2])
                            doc.Application session input.Number h.Source h.Destination (p+3) info[3..]
                        else
                            doc.Sensitive <- true
                            doc.Issue ParseStatus.Partial at 1 "缺少 LLC 或分段上下文"
                    elif kind="SNRM" || kind="UA" || kind="DISC" then
                        session.Reset()
                        if info.Length>0 then doc.Field "协商参数" "Parameters" p info.Length (Analysis.hex info)
                    elif info.Length>0 then doc.Field "信息域" "Information" p info.Length (Analysis.hex info)
                with :? System.InvalidOperationException as e ->
                    session.Reset()
                    doc.Issue ParseStatus.Error 3 (n-6) e.Message
                doc.Finish()

    let hdlc = Analysis.definition "iec46" "IEC 62056-46（HDLC）" true beginHdlc
