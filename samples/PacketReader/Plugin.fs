namespace PacketReader

open System.Xml.Linq
open MyDebugTools.Contracts

type Plugin() =
    interface IDesktopPlugin with
        member _.Activate reg =
            let version = typeof<Plugin>.Assembly.GetName().Version.Build
            let mutable hits = 0
            let reader xml (options:Map<string,string>) (input:ParseInput) =
                let bytes = input.Bytes.Slice input.Offset
                if bytes.Span[0]<>0xAAuy then ParseStep.Unknown
                elif bytes.Length<2 then ParseStep.NeedMore "AA 后还需要一个字节"
                else
                    hits <- hits+1
                    let n = int bytes.Span[1]
                    let label = Map.tryFind "label" options |> Option.filter ((<>) "") |> Option.defaultValue "数值"
                    let field = {Name=label;Data=n.ToString("X2");Note = $"v{version} · 第 {hits} 次 · {n}";Start=1;Length=1}
                    ParseStep.Frame {
                        Length=2;Direction="未知";Summary = $"字节 {n}";Status=ParseStatus.Success
                        Fields=[field];Sensitive=false;Problems=[]
                        Xml=if xml then Some(XElement(XName.Get "Byte",n).ToString()) else None }
            for id,title,xml in ["byte","单字节",false;"xml","单字节 XML",true] do
                (reg :?> IParserRegistry).Register {
                    Id="example."+id;Title=title;PageId=AnalyzerPoint.Page;PointId=AnalyzerPoint.Parsers
                    MinVersion=1;MaxVersion=1;ProducesXml=xml;Begin=reader xml
                    Options=if xml then [] else [{OptionKey="label";Label="字段名";Secret=false}] }
