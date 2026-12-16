namespace MyDebugTools.Devices.Analysis

open System
open MyDebugTools.Contracts

type LocatedFrame = {
    Number:int
    Offset:int
    Raw:byte[]
    Result:ParsedFrame
    Range:int -> int -> int * int
}
type Report = { Frames:LocatedFrame[]; Error:(int * string) option }

module Analysis =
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

    let scan (text:string) =
        let positions = ResizeArray<int>()
        let mutable i = 0
        let mutable error = None
        while i<text.Length && error.IsNone do
            if Char.IsWhiteSpace text[i] then i <- i+1
            elif not (Char.IsAsciiHexDigit text[i]) then error <- Some(i,$"第 {i+1} 个字符非法")
            elif i+1=text.Length || Char.IsWhiteSpace text[i+1] then error <- Some(i,$"第 {i+1} 个字符只有半个字节")
            elif not (Char.IsAsciiHexDigit text[i+1]) then error <- Some(i+1,$"第 {i+2} 个字符非法")
            else
                positions.Add i
                i <- i+2
        positions.ToArray(),error

    let private validate (parser:ProtocolParser) (input:ParseInput) step =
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
                        Xml.Linq.XDocument.Load reader |> ignore
                    step
                with :? Xml.XmlException -> invalid "无效 XML"
        | _ -> step

    let run (parser:ProtocolParser) options (cancellation:Threading.CancellationToken) (text:string) =
        cancellation.ThrowIfCancellationRequested()
        let positions,error = scan text
        let frames = ResizeArray<LocatedFrame>()
        let mutable problem = error
        if error.IsNone && positions.Length=0 then problem <- Some(0,"请输入十六进制报文")
        if problem.IsNone then
            let bytes = Array.zeroCreate<byte> positions.Length
            positions |> Array.iteri (fun i p -> bytes[i] <- Byte.Parse(text.AsSpan(p,2),Globalization.NumberStyles.HexNumber))
            let add offset (result:ParsedFrame) =
                let range start count = positions[offset+start],positions[offset+start+count-1]+2
                frames.Add {Number=frames.Count+1;Offset=offset;Raw=bytes[offset..offset+result.Length-1];Result=result;Range=range}
            let allowed = parser.Options |> List.map _.OptionKey |> Set.ofList
            let beginRun = lazy (parser.Begin (options |> Map.filter (fun key _ -> allowed.Contains key)))
            let parse input =
                try beginRun.Value input |> validate parser input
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
        {Frames=frames.ToArray();Error=problem}
