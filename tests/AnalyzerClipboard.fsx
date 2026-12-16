// dotnet fsi --gui- --lib:src/Desktop/bin/Debug/net10.0/win-x64 tests/AnalyzerClipboard.fsx
#r "Avalonia.Base.dll"
#r "Avalonia.Controls.dll"
#r "Avalonia.Desktop.dll"
#r "AvaloniaEdit.dll"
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
    let filterColors =
        ["成功 1";"部分解析 0";"帧错误 1";"数据不完整 0";"未识别 0"]
        |> List.map (fun title ->
            let item = descendants() |> controls<Button> |> Seq.find (fun b -> string b.Content=title)
            string item.Foreground)
    if List.distinct filterColors |> List.length <> 5 then failwith "五种状态应具有独立颜色"
    click "部分解析 0"
    if descendants() |> controls<Button> |> Seq.exists (fun b -> string b.Content="复制原文") then failwith "空筛选残留帧详情"
    click "帧错误 1"
    if not ((copy "复制字段列表").Contains("帧错误")) then failwith "错误筛选丢失"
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
    let xmlView () =
        let view = descendants() |> controls<SyntaxEditor> |> Seq.exactlyOne
        if not view.IsReadOnly || isNull view.SyntaxHighlighting then failwith "XML 未使用只读高亮编辑器"
        view
    editor.Text <- "000100010001001BC1018500010000603534FF0200090C504541303030353339333533"
    click "解析"
    let fields = copy "复制字段列表"
    if not (fields.Contains("PEA000539353") && fields.Contains("高优先级")) then failwith "缺少中文解读"
    let view = xmlView()
    if view.Text<>copy "复制 XML" then failwith "XML 展示与复制内容不同"
    let start = view.Text.IndexOf("<ClassId ")
    let finish = view.Text.IndexOf("</LogicalName>") + "</LogicalName>".Length
    view.Select(start,finish-start)
    if copy "复制选中内容"<>view.Text[start..finish-1] then failwith "跨行复制 XML 失败"
    view.CaretOffset <- view.Text.IndexOf("<LogicalName ")+1
    click "定位 XML 字段"
    if editor.SelectedText<>"0000603534FF" then failwith "XML 字段定位失败"
    let parameter name =
        descendants() |> controls<TextBox>
        |> Seq.find (fun box -> Avalonia.Automation.AutomationProperties.GetName(box)=name)
    let checkDefaults () =
        for name,value in ["全局加密密钥","000102030405060708090A0B0C0D0E0F"
                           "认证密钥","D0D1D2D3D4D5D6D7D8D9DADBDCDDDEDF"] do
            let box = parameter name
            if box.Text<>value || box.PasswordChar<>'●' then failwith $"{name} 未正确预填或遮挡"
    for index in [1;2] do
        picker.SelectedIndex <- index
        checkDefaults()
    // Suite 0 GET, sender MST-TEST, counter 7, encrypted with the two public test sequences.
    editor.Text <- "0001001000010020C81E300000000787656482B88311FEB52576E7B306218DFCAC3F01FF6488DAA8"
    checkDefaults()
    let title = parameter "系统标题（发送方）"
    if not (String.IsNullOrEmpty title.Text) then failwith "系统标题不应预填"
    title.Text <- "4D53542D54455354"
    click "应用并验证"
    if not ((copy "复制 XML").Contains("GetRequestNormal")) then failwith "默认密钥未解密测试报文"
    click "清除临时参数"
    if (copy "复制 XML").Contains("Decrypted") then failwith "清除后仍显示明文"
    for name in ["系统标题（发送方）";"全局加密密钥";"认证密钥"] do
        if not (String.IsNullOrEmpty (parameter name).Text) then failwith $"{name} 未清空"
    title.Text <- "4D53542D54455354"
    click "恢复默认密钥"
    checkDefaults()
    if title.Text<>"4D53542D54455354" then failwith "恢复密钥改变了系统标题"
    (parameter "认证密钥").Text <- String('1',32)
    editor.Text <- "RX 00"
    checkDefaults()
    if not (String.IsNullOrEmpty title.Text) then failwith "更换报文后保留了旧标题"
    let trace =
        "RX 000100100001003E603CA109060760857405080103A60A04084D53542D54455354BE230421211F3000000006D466209BE330979C5EE46AE930D1D8180FE173DACBFA439A0DB0\n"+
        "TX 000100010010004A6148A109060760857405080103A203020100A305A103020100A40A04084D45544552303031BE230421281F3000000009F48F17188886D285F76EC3C541C9ABB3A04164811C0A7A49193A\n"+
        "RX 0001001000010020C81E300000000787656482B88311FEB52576E7B306218DFCAC3F01FF6488DAA8\n"+
        "TX 000100010010001CCC1A300000000AD1D75361F59475F7EA079728D9549692FB57E51762"
    click "清空输入"
    title.Text <- "4D45544552303031"
    editor.Text <- trace
    if title.Text<>"4D45544552303031" then failwith "首次粘贴丢失手填标题"
    title.Text <- ""
    click "解析"
    click "成功 4"
    let frames = descendants() |> controls<ListBox> |> Seq.head
    frames.SelectedIndex <- 3
    if not ((copy "复制 XML").Contains("AARE · 帧 2")) then failwith "未使用应答方标题"
    frames.SelectedIndex <- 2
    if not ((copy "复制 XML").Contains("AARQ · 帧 1")) then failwith "未使用请求方标题"
    if not (String.IsNullOrEmpty title.Text) then failwith "自动标题占用了手填字段"
    title.Text <- "4D45544552303031"
    click "应用并验证"
    click "帧错误 2"
    let failed = copy "复制 XML"
    if not (failed.Contains("手动填写")) || failed.Contains("Decrypted") then failwith "手填优先级错误"
    title.Text <- ""
    click "应用并验证"
    click "成功 4"
    let first = "000100010010000CC402C1000000000100020500"
    let second = "000100010010000DC402C1010000000200030004D2"
    editor.Text <- "[10:03:04] 接收 "+first+"\n[10:03:05] 接收 "+second
    click "解析"
    click "重组报文 1"
    let assembled = XDocument.Parse(copy "复制重组 XML")
    if not ((xmlView()).Text.Contains("1234")) then failwith "重组 XML 未高亮"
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
