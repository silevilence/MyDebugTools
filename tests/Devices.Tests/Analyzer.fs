module AnalyzerTests

open System
open System.Threading
open Xunit
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter
open MyDebugTools.Devices.Analysis
open MyDebugTools.Host

let sample = "68 39 02 50 79 08 13 68 11 04 33 32 35 33 D1 16"
let analyze parser text = Analysis.run parser Map.empty CancellationToken.None text
let single parser text = (analyze parser text).Frames |> Array.exactlyOne
let read = single Read645.parser

[<Fact>]
let SampleA () =
    use host = new Host()
    host.Add {Id=AnalyzerPoint.Page;Title="协议解析";Core=false;Create=fun () -> AnalyzerPlugin()}
    host.Enable AnalyzerPoint.Page
    Assert.Equal("parser",host.Interfaces.Head.Points.Head.Id)
    for prefix in ["";"FE fe "] do
        let frame = read (prefix+sample.ToLowerInvariant().Replace(" ","\t\n"))
        let result = frame.Result
        Assert.Equal(ParseStatus.Success,result.Status)
        Assert.Equal((if prefix="" then 16 else 18),result.Length)
        let list = Analysis.copyFields result
        for value in ["主站下行";"130879500239";"D7=0";"00 FF 02 00";"0002FF00";"当前反向有功电能数据块";"计算 D1"] do
            Assert.Contains(value,list)
        Assert.DoesNotContain("0.00",list)
        let field = result.Fields |> List.find (fun f -> f.Name="地址域")
        Assert.Equal(prefix.Length+4,frame.Range field.Start field.Length |> fst)

[<Fact>]
let Stream () =
    let text = "AA\n"+sample.Replace("D1","D0")+sample+sample+"99 68 02"
    let frames = (analyze Read645.parser text).Frames
    Assert.Equal<int>([|0;1;17;33;49;50|],frames |> Array.map _.Offset)
    Assert.Equal<ParseStatus>([|ParseStatus.Unknown;ParseStatus.Error;ParseStatus.Success;ParseStatus.Success;ParseStatus.Unknown;ParseStatus.Incomplete|],frames |> Array.map _.Result.Status)
    Assert.Equal("CS 期望 D1，实收 D0",frames[1].Result.Problems.Head.Message)
    Assert.Equal(text.IndexOf("D0"),fst (frames[1].Range 14 1))
    for value,at in ["68\n 1",4;"68 g1",3;"6 8",0] do
        Assert.Equal(at,(analyze Read645.parser value).Error.Value |> fst)
    let mismatch = analyze Read645.parser (sample.Replace("04","20")+sample)
    Assert.Equal(ParseStatus.Error,mismatch.Frames[0].Result.Status)
    Assert.Equal(ParseStatus.Success,mismatch.Frames[1].Result.Status)
    Assert.Throws<OperationCanceledException>(fun () -> Analysis.run Read645.parser Map.empty (CancellationToken true) sample |> ignore) |> ignore
