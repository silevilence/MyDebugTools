// dotnet fsi --gui- --lib:src/Desktop/bin/Debug/net10.0/win-x64 tests/AnalyzerClipboard.fsx
#r "Avalonia.Base.dll"
#r "Avalonia.Controls.dll"
#r "Avalonia.Desktop.dll"
#r "MyDebugTools.Contracts.dll"
#r "MyDebugTools.Host.dll"
#r "Devices.dll"

open System
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Interactivity
open Avalonia.LogicalTree
open Avalonia.Threading
open MyDebugTools.Contracts
open MyDebugTools.Host
open MyDebugTools.Devices.Analysis

let clipboard =
    let mutable data:IAsyncDataTransfer = null
    {new IClipboard with
        member _.ClearAsync() = data <- null; Task.CompletedTask
        member _.SetDataAsync(value) = data <- value; Task.CompletedTask
        member _.FlushAsync() = Task.CompletedTask
        member _.TryGetDataAsync() = Task.FromResult(data)
        member _.TryGetInProcessDataAsync() = Task.FromResult(data)}

let controls<'T> (nodes:seq<ILogical>) =
    nodes |> Seq.choose (fun x -> match box x with :? 'T as c -> Some c | _ -> None)

let check () =
    AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting() |> ignore
    use host = new Host()
    host.Add {Id=AnalyzerPoint.Page;Title="协议解析";Core=false;Create=fun () -> AnalyzerPlugin(fun _ -> clipboard)}
    host.Enable AnalyzerPoint.Page
    let root = host.Pages.Head.Create()
    let descendants () = root.GetLogicalDescendants()
    let editor = descendants() |> controls<TextBox> |> Seq.head
    let picker = descendants() |> controls<ComboBox> |> Seq.head
    let click title =
        let find () = descendants() |> controls<Button> |> Seq.tryFind (fun b -> string b.Content=title)
        let mutable attempts = 0
        while (find()).IsNone && attempts<200 do
            Dispatcher.UIThread.RunJobs()
            Thread.Sleep 10
            attempts <- attempts+1
        match find() with
        | Some b -> b.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
        | None -> failwith $"未找到 {title}"
    let copy title =
        clipboard.ClearAsync().Wait()
        click title
        clipboard.TryGetTextAsync().GetAwaiter().GetResult()
    let a = "68 39 02 50 79 08 13 68 11 04 33 32 35 33 D1 16"
    let mode = descendants() |> controls<ComboBox> |> Seq.item 1
    editor.Text <- "2026-12-16 [TX] COM12 9600 8N1 → "+a+" ; 16 Bytes"
    click "解析"
    if copy "复制原文"<>a then failwith "复制的帧混入日志"
    mode.SelectedIndex <- 2
    let rule = descendants() |> controls<TextBox> |> Seq.item 1
    rule.Text <- @"正文=(?<data>[0-9A-F ]+)"
    editor.Text <- "忽略="+a+" 正文="+a
    click "解析"
    click "全部 1"
    if copy "复制原文"<>a then failwith "自定义提取失败"
    mode.SelectedIndex <- 1
    editor.Text <- a.Replace("D1","D0")+a
    click "解析"
    click "成功 1"
    if copy "复制原文"<>a then failwith "未复制选中帧"
    if not ((copy "复制字段列表").Contains("当前反向有功电能数据块")) then failwith "缺少标识名称"
    editor.Text <- "68010000000000681410333333333333333333333333AB8967453916"
    click "解析"
    if not ((copy "复制字段列表").Contains("••")) then failwith "口令未遮挡"
    if not (String.IsNullOrEmpty(copy "复制原文")) then failwith "缺少复制确认"
    click "确认复制敏感原文"
    mode.SelectedIndex <- 0
    for index,frame,name in [1,"7EA0190321326FD8E6E600C001C1000100002A0000FF020012807E","HDLC"
                             2,"000100100001000DC001C1000100002A0000FF0200","Wrapper"] do
        picker.SelectedIndex <- index
        editor.Text <- frame+frame
        click "解析"
        click "成功 2"
        let list = descendants() |> controls<ListBox> |> Seq.head
        for i in 0..1 do
            list.SelectedIndex <- i
            let xml = XDocument.Parse(copy "复制 XML")
            if xml.Root.Name.LocalName<>name || Seq.isEmpty (xml.Descendants(XName.Get "GetRequestNormal")) then
                failwith "复制单帧 XML 失败"
    let first = "000100010010000CC402C1000000000100020500"
    let second = "000100010010000DC402C1010000000200030004D2"
    editor.Text <- "[10:03:04] 接收 "+first+"\n[10:03:05] 接收 "+second
    click "解析"
    click "重组报文 1"
    let assembled = XDocument.Parse(copy "复制重组 XML")
    if assembled.Root.Name.LocalName<>"Reassembled" || assembled.Root.Value<>"1234" then failwith "重组数据错误"
    click "帧 2"
    if editor.SelectedText<>second then failwith "未定位到第二帧"
    click "重组报文 1"
    click "帧 1"
    if editor.SelectedText<>first then failwith "未定位到第一帧"
    editor.Text <- "RX "+first
    click "解析"
    click "全部 1"
    if descendants() |> controls<Button> |> Seq.exists (fun b -> string b.Content="重组报文 1") then failwith "重组未清空"
    // Unloading must wait for the parser worker, including cleanup after cancellation.
    use started = new ManualResetEventSlim()
    use stopped = new ManualResetEventSlim()
    let slow =
        Analysis.definition "test.slow" "等待取消" false (fun options input ->
            if not options.IsEmpty then failwith "收到其他解析器的选项"
            started.Set()
            input.Cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds 5.) |> ignore
            Thread.Sleep 30
            stopped.Set()
            ParseStep.NeedMore "过期结果")
    let plugin =
        {new IDesktopPlugin with
            member _.Activate reg = (reg :?> IParserRegistry).Register slow}
    host.Add {Id="test.slow";Title="等待取消";Core=false;Create=fun () -> plugin}
    host.Enable "test.slow"
    if (copy "复制 XML").Contains("Wrapper") |> not then failwith "无关插件改变了当前结果"
    picker.SelectedIndex <- 3
    editor.Text <- a
    click "解析"
    if not (started.Wait(TimeSpan.FromSeconds 3.)) then failwith "后台工作未启动"
    picker.SelectedIndex <- 0
    host.Disable "test.slow"
    if not stopped.IsSet then failwith "后台解析未停止"
    click "解析"
    if copy "复制原文"<>a then failwith "旧结果覆盖当前帧"
    printfn "PASS 0013 · isolated clipboard, log extraction, masked fields, XML, reassembly and source navigation, worker cancellation"

let mutable failure = None
let thread = Thread(ThreadStart(fun () -> try check() with e -> failure <- Some e))
thread.SetApartmentState(ApartmentState.STA)
thread.Start()
if not (thread.Join(TimeSpan.FromSeconds 30.)) then Environment.Exit(2)
failure |> Option.iter raise
