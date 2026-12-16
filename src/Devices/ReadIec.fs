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
