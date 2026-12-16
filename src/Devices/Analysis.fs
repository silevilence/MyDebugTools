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

    let run (parser:ProtocolParser) options cancellation (text:string) =
        let positions = [|for i in 0..text.Length-1 do if not (Char.IsWhiteSpace text[i]) then yield i|]
        let frame data result =
            let range start count = positions[start*2],positions[(start+count)*2-1]+1
            {Number=1;Offset=0;Raw=data;Result=result;Range=range}
        let fail msg = {Frames=[||];Error=Some(0,msg)}
        try
            let bytes = positions |> Array.map (fun i -> text[i]) |> String |> Convert.FromHexString
            match parser.Begin options {Bytes=ReadOnlyMemory bytes;Offset=0;Number=1;Cancellation=cancellation} with
            | ParseStep.Frame f when f.Length=bytes.Length -> {Frames=[|frame bytes f|];Error=None}
            | ParseStep.NeedMore reason -> fail reason
            | _ -> fail "请检查帧边界及协议"
        with :? FormatException -> fail "请检查十六进制输入"
