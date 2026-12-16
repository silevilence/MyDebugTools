namespace MyDebugTools.Devices.Analysis

open System
open System.Xml.Linq
open MyDebugTools.Contracts

type LocatedFrame = {
    Number:int
    Offset:int
    Log:string option
    Raw:byte[]
    Result:ParsedFrame
    Range:int -> int -> int * int
}
type ReassembledMessage = { Title:string; Sources:int[]; Document:string }
type Report = { Frames:LocatedFrame[]; Reassembled:ReassembledMessage[]; Error:(int * string) option }

module Analysis =
    let isIec (parser:ProtocolParser) = parser.Id="iec46" || parser.Id="iec47"
    let hex (bytes:byte[]) = BitConverter.ToString(bytes).Replace('-',' ')
    let copyFields (result:ParsedFrame) =
        [ result.Direction+" · "+result.Summary
          "帧域\t数据\t说明"
          for f in result.Fields do $"{f.Name}\t{f.Data}\t{f.Note}" ]
        |> String.concat Environment.NewLine

    let definition id title xml start : ProtocolParser =
        { Id=id; Title=title; PageId=AnalyzerPoint.Page; PointId=AnalyzerPoint.Parsers
          MinVersion=1; MaxVersion=1; ProducesXml=xml; Options=[]; Begin=start }

    let fragment length status message =
        {Length=length;Status=status;Summary=message;Direction="方向未知";Fields=[];Xml=None
         Problems=[{At=0;Count=length;Message=message}];Sensitive=true}

    let scan = LogInput.strict

    // A final block can itself span HDLC frames. Keep only the complete inner value.
    let private assembled (doc:XDocument) =
        doc.Descendants(XName.Get "Reassembled")
        |> Seq.tryLast
        |> Option.map (fun node ->
            let get key = node.Attribute(XName.Get key).Value
            let service = get "Service"
            let title = if get "Layer"="HDLC" then $"HDLC 分段 · {service}" else $"{service} 分块"
            {Title=title;Sources=(get "SourceFrames").Split(',') |> Array.map int;Document=node.ToString()})

    let private validate (messages:ResizeArray<ReassembledMessage>) (parser:ProtocolParser) (input:ParseInput) step =
        let remaining = input.Bytes.Length-input.Offset
        let invalid reason = ParseStep.Frame(fragment remaining ParseStatus.Error $"解析器 {parser.Id} · {reason}")
        match step with
        | ParseStep.Frame f ->
            let outside at size = at<0 || size<=0 || at>f.Length-size
            if f.Length<=0 || f.Length>remaining then invalid "帧长度为零或越界"
            elif f.Fields |> List.exists (fun x -> outside x.Start x.Length) ||
                 f.Problems |> List.exists (fun p -> outside p.At p.Count) then invalid "字段或诊断越界"
            else
                try
                    for xml in Option.toList f.Xml do
                        use reader = Xml.XmlReader.Create(new IO.StringReader(xml))
                        let doc = XDocument.Load reader
                        if f.Status=ParseStatus.Success && isIec parser then
                            assembled doc |> Option.iter messages.Add
                    step
                with :? Xml.XmlException -> invalid "无效 XML"
        | _ -> step

    let runWith mode (parser:ProtocolParser) options (cancellation:Threading.CancellationToken) (text:string) =
        cancellation.ThrowIfCancellationRequested()
        let frames = ResizeArray<LocatedFrame>()
        let messages = ResizeArray<ReassembledMessage>()
        let allowed = parser.Options |> List.map _.OptionKey |> Set.ofList
        let settings = options |> Map.filter (fun key _ -> allowed.Contains key)
        let sessions = Collections.Generic.Dictionary<string,Lazy<ParseInput -> ParseStep>>()
        let mutable total = 0
        let read (packet:LogInput.Packet) =
            let positions = packet.Positions
            let bytes = LogInput.bytes text positions
            let log = packet.Origin |> Option.map (fun o ->
                if o.Info="" then $"行 {o.Line}" else $"行 {o.Line} · {o.Info}")
            let channel =
                if isIec parser then packet.Origin |> Option.map _.Channel |> Option.defaultValue ""
                else ""
            if not (sessions.ContainsKey channel) then sessions[channel] <- lazy (parser.Begin settings)
            let beginRun = sessions[channel]
            let add offset (result:ParsedFrame) =
                let range start count = positions[offset+start],positions[offset+start+count-1]+2
                frames.Add {Number=frames.Count+1;Offset=total+offset;Log=log;Raw=bytes[offset..offset+result.Length-1];Result=result;Range=range}
            let parse input =
                try beginRun.Value input |> validate messages parser input
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested -> reraise()
                | _ -> ParseStep.Frame(fragment (bytes.Length-input.Offset) ParseStatus.Error $"解析器 {parser.Id} 执行异常")
            let mutable i,first = 0,0
            let noise () =
                if i>first then add first (fragment (i-first) ParseStatus.Unknown "未识别的字节")
            while i<bytes.Length do
                cancellation.ThrowIfCancellationRequested()
                let input = {Bytes=ReadOnlyMemory bytes;Offset=i;Number=frames.Count+(if i>first then 2 else 1);Cancellation=cancellation}
                match parse input with
                | ParseStep.Unknown -> i <- i+1
                | step ->
                    noise()
                    let result =
                        match step with
                        | ParseStep.Frame f -> f
                        | ParseStep.NeedMore reason -> fragment (bytes.Length-i) ParseStatus.Incomplete reason
                        | _ -> fragment (bytes.Length-i) ParseStatus.Error $"解析器 {parser.Id} 返回范围无效"
                    add i result
                    i <- i+result.Length
                    first <- i
            noise()
            total <- total+bytes.Length
        match LogInput.extract mode parser.Id cancellation text with
        | Error e -> {Frames=[||];Reassembled=[||];Error=Some e}
        | Ok packets ->
            for packet in packets do read packet
            {Frames=frames.ToArray();Reassembled=messages.ToArray();Error=None}

    let run parser options token text = runWith InputMode.Auto parser options token text
