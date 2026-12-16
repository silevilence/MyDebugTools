namespace MyDebugTools.Devices.Analysis

open System
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open MyDebugTools.Contracts
open MyDebugTools.Devices.Ui

module private Display =
    open Avalonia.FuncUI.DSL
    open Avalonia.FuncUI.VirtualDom
    let heading text =
        TextBlock.create [TextBlock.text text;TextBlock.fontSize 14.;TextBlock.fontWeight FontWeight.SemiBold]
        |> VirtualDom.create
    let mono = FontFamily("Cascadia Mono, Consolas")
    let label text = TextBlock(Text=text,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center)
    let named name (c:#Control) = AutomationProperties.SetName(c :> Control,name); c
    let accent (b:Button) = b.Classes.Add "accent"; b
    let quiet (b:Button) =
        b.Background <- Brushes.Transparent
        b.Padding <- Thickness(5.,3.)
        b
    let status = function
        | ParseStatus.Success -> "成功"
        | ParseStatus.Partial -> "部分解析"
        | ParseStatus.Error -> "帧错误"
        | ParseStatus.Incomplete -> "数据不完整"
        | ParseStatus.Unknown -> "未识别"
    let tableRow (a:Control) (b:Control) (c:Control) =
        let grid = Grid(ColumnDefinitions=ColumnDefinitions("1*,1.45*,2.5*"),ColumnSpacing=8.,Margin=Thickness(4.))
        Grid.SetColumn(b,1)
        Grid.SetColumn(c,2)
        for item in [a;b;c] do grid.Children.Add item
        grid

open Display

type private AnalyzerPage(registry:IParserRegistry,clipboard:Control -> IClipboard) =
    let picker = ComboBox(MinWidth=235.) |> named "解析协议"
    let input =
        TextBox(AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=96.,FontFamily=mono,
                PlaceholderText="粘贴十六进制报文或通信日志，自动忽略帧外文字") |> named "十六进制报文"
    let mode = ComboBox(ItemsSource=[|"自动提帧";"纯十六进制";"自定义规则"|],SelectedIndex=0) |> named "输入模式"
    let pattern = TextBox(IsVisible=false,FontFamily=mono,PlaceholderText= @"正则表达式，例如 payload=(?<data>[0-9A-Fa-f ]+)") |> named "提取规则"
    let inputMode () =
        match mode.SelectedIndex with
        | 1 -> InputMode.Hex
        | 2 -> InputMode.Pattern (string pattern.Text)
        | _ -> InputMode.Auto
    let count = label "支持通信日志和十六进制报文"
    let updateCount () =
        let bytes,error = Analysis.scan (string input.Text)
        count.Text <-
            match inputMode(),error with
            | InputMode.Pattern _,_ -> "按正则表达式提取"
            | InputMode.Auto,Some _ -> "解析时自动提取完整帧"
            | _,Some (_,why) -> $"{bytes.Length} 字节 · {why}"
            | _ -> $"{bytes.Length} 字节"
    let notice = label ""
    let empty = stack [
        WorkspaceUi.section "粘贴通信日志或报文，选择协议后解析"
        label "内置协议自动识别帧边界，忽略时间戳、串口参数和收发标记。"
        label "645 显示字段列表，46 和 47 逐帧输出 XML。点击字段可定位到原始字节。" ]
    let body = StackPanel(Spacing=8.)
    let directory = StackPanel(Spacing=6.)
    let optionPanel = WrapPanel()
    let optionsView = Expander(Header="解析选项",Content=optionPanel,HorizontalAlignment=HorizontalAlignment.Stretch)
    let mutable applyOptions = ignore
    let mutable edits : (string * TextBox) list = []
    let mutable parsers : (string*ProtocolParser)[] = [||]
    let mutable job : CancellationTokenSource option = None
    let workers = ResizeArray<Task<Report>>()
    let mutable refreshing = false
    let selected () = parsers |> Array.tryItem picker.SelectedIndex |> Option.map snd
    let invalidate () =
        job |> Option.iter (fun c -> c.Cancel())
        job <- None
        if body.Children.Count>0 then
            body.IsEnabled <- false
            body.Opacity <- 0.5
            notice.Text <- "输入已修改，结果已过期。请重新解析。"
        else notice.Text <- ""
    let clear () =
        body.Children.Clear()
        empty.IsVisible <- true
        body.IsEnabled <- true
        body.Opacity <- 1.
        notice.Text <- ""
    let stop () =
        job |> Option.iter (fun c -> c.Cancel())
        job <- None
        // Only wait for the worker itself. Its continuation runs on the UI thread.
        for work in workers do
            try work.GetAwaiter().GetResult() |> ignore
            with :? OperationCanceledException -> ()
        workers.Clear()
    let showOptions () =
        invalidate()
        clear()
        updateCount()
        optionPanel.Children.Clear()
        edits <- [
            for parser in selected() |> Option.toList do
                for spec in parser.Options do
                    let box = TextBox(Width=230.,FontFamily=mono) |> named spec.Label
                    if spec.Secret then box.PasswordChar <- '●'
                    box.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then invalidate(); clear())
                    optionPanel.Children.Add(row [label spec.Label;box])
                    yield spec.OptionKey,box ]
        let secure = selected() |> Option.exists (fun p -> p.Id="iec46" || p.Id="iec47")
        optionsView.IsVisible <- not edits.IsEmpty
        optionsView.IsExpanded <- not secure
        optionsView.Header <- if secure then "受保护报文（Suite 0） · 临时测试参数" else "解析选项"
        if not edits.IsEmpty then
            if secure then
                optionPanel.Children.Add(label "发送方标题填 16 位十六进制数，两把密钥各 32 位。仅用于当前报文，不读取或保存设备凭据。")
                optionPanel.Children.Add(button "应用并验证" (fun () -> applyOptions()))
            optionPanel.Children.Add(button "清除临时参数" (fun () ->
                for _,box in edits do box.Text <- ""
                if not (String.IsNullOrWhiteSpace input.Text) then applyOptions()))
    let locate (frame:LocatedFrame) start size =
        let first,last = frame.Range start size
        input.Focus() |> ignore
        input.SelectionStart <- first
        input.SelectionEnd <- last
        notice.Text <- $"已定位 · 字节 {frame.Offset+start}–{frame.Offset+start+size-1} · 原文第 {first+1} 个字符"
    let copy text = task {
        try
            do! (clipboard input).SetTextAsync text
            notice.Text <- "已复制到剪贴板"
        with _ -> notice.Text <- "无法写入剪贴板"
    }
    let detail protocol (frame:LocatedFrame) =
        let r = frame.Result
        let actions = WrapPanel()
        let raw = Button(Content="复制原文")
        let mutable warned = false
        raw.Click.Add(fun _ ->
            if r.Sensitive && not warned then
                warned <- true
                raw.Content <- "确认复制敏感原文"
                notice.Text <- "原文可能含口令，请确认后复制并在分享前脱敏。"
            else
                warned <- false
                raw.Content <- "复制原文"
                copy (Analysis.hex frame.Raw) |> ignore)
        actions.Children.Add raw
        if not r.Fields.IsEmpty then actions.Children.Add(button "复制字段列表" (fun () -> copy (Analysis.copyFields r) |> ignore))
        r.Xml |> Option.iter (fun xml -> actions.Children.Add(button "复制 XML" (fun () -> copy xml |> ignore)))
        let content = StackPanel(Spacing=4.)
        let tabs = WrapPanel()
        let selectTab index =
            tabs.Children |> Seq.iteri (fun i item -> item.Classes.Set("accent",(i=index)))
        let mutable showRaw = fun (_:int) (_:int) -> ()
        let explain focus =
            selectTab 0
            content.Children.Clear()
            if not r.Fields.IsEmpty then content.Children.Add(tableRow (heading "帧域") (heading "数据") (heading "说明"))
            for f in r.Fields do
                let data = label f.Data
                data.FontFamily <- mono
                let link = button data (fun () -> showRaw f.Start f.Length) |> quiet |> named (f.Name+" "+f.Data)
                if focus>=f.Start && focus-f.Start<f.Length then link.Background <- SolidColorBrush(Color.Parse "#406492EA")
                content.Children.Add(tableRow (label f.Name) link (label f.Note))
            for xml in Option.toList r.Xml do
                let lines = xml.Split('\n')
                for line in lines do
                    let text = label (line.TrimEnd())
                    text.FontFamily <- mono
                    let attribute name =
                        let m = Text.RegularExpressions.Regex.Match(line,$"\\s{name}=\"([0-9]+)\"")
                        Int32.TryParse m.Groups[1].Value
                    match attribute "Offset",attribute "Length" with
                    | (true,at),(true,len) when len>0 && at<=r.Length-len ->
                        let link = button text (fun () -> showRaw at len) |> quiet
                        if focus>=at && focus-at<len then link.Background <- SolidColorBrush(Color.Parse "#406492EA")
                        content.Children.Add link
                    | _ -> content.Children.Add text
            if content.Children.Count=0 then content.Children.Add(label r.Summary)
        showRaw <- fun start size ->
            selectTab 1
            content.Children.Clear()
            if size>0 then locate frame start size
            let bytes = WrapPanel()
            for i,b in Array.indexed frame.Raw do
                let chip = button (b.ToString("X2")) (fun () -> locate frame i 1; explain i) |> quiet
                chip.FontFamily <- mono
                ToolTip.SetTip(chip,$"字节 {frame.Offset+i}")
                if i>=start && i-start<size then chip.Background <- SolidColorBrush(Color.Parse "#506492EA")
                bytes.Children.Add chip
            content.Children.Add(label "点击字节反查所属字段")
            content.Children.Add bytes
        let diagnostics () =
            selectTab 2
            content.Children.Clear()
            if r.Problems.IsEmpty then content.Children.Add(label "未发现问题")
            for p in r.Problems do
                content.Children.Add(label $"字节 {frame.Offset+p.At} · {p.Message}")
                content.Children.Add(button "定位字节" (fun () -> showRaw p.At p.Count))
        tabs.Children.Add(button "解读" (fun () -> explain -1))
        tabs.Children.Add(button "原始字节" (fun () -> showRaw 0 0))
        tabs.Children.Add(button $"诊断 ({r.Problems.Length})" diagnostics)
        if r.Fields.IsEmpty && r.Xml.IsNone then diagnostics() else explain -1
        stack [
            WorkspaceUi.section $"帧 {frame.Number} · {protocol} · {r.Direction}"
            label $"偏移 {frame.Offset}–{frame.Offset+r.Length-1} · {r.Length} 字节 · {r.Summary}"
            for origin in Option.toList frame.Log do label origin
            actions
            tabs
            content ]
    let combinedDetail jump (message:ReassembledMessage) =
        let sources = WrapPanel()
        sources.Children.Add(label "来源帧  ")
        for number in message.Sources do
            sources.Children.Add(button $"帧 {number}" (fun () -> jump number) |> quiet)
        stack [
            WorkspaceUi.section message.Title
            sources
            button "复制重组 XML" (fun () -> copy message.Document |> ignore)
            SelectableTextBlock(Text=message.Document,FontFamily=mono,TextWrapping=TextWrapping.Wrap) ]
    let render isIec protocol (report:Report) =
        clear()
        for at,msg in Option.toList report.Error do
            notice.Text <- msg
            input.SelectionStart <- at
            input.SelectionEnd <- min (at+1) (string input.Text).Length
        let frames = report.Frames
        if frames.Length>0 then
            let total = frames |> Array.sumBy _.Result.Length
            count.Text <- $"{frames.Length} 帧 · {total} 字节"
            let filters = WrapPanel()
            let list = ListBox(MaxHeight=480.,VerticalAlignment=VerticalAlignment.Top) |> named "帧列表"
            let right = ContentControl(HorizontalContentAlignment=HorizontalAlignment.Stretch)
            let messages = report.Reassembled
            let rawTab = Button(Content = $"原始帧 {frames.Length}")
            let combinedTab = Button(Content = $"重组报文 {messages.Length}",IsEnabled=(messages.Length>0))
            let mutable show : int -> unit = ignore
            list.SelectionChanged.Add(fun _ -> if list.SelectedIndex>=0 then show list.SelectedIndex)
            let listTitle = WorkspaceUi.section "帧列表"
            let bind raw title (items:TextBlock[]) index display =
                rawTab.Classes.Set("accent",raw)
                combinedTab.Classes.Set("accent",not raw)
                filters.IsVisible <- raw
                listTitle.Text <- title
                list.SelectedIndex <- -1
                show <- display
                list.ItemsSource <- items
                list.SelectedIndex <- index
                if index>0 then list.ScrollIntoView(index)
            let filter title (items:LocatedFrame[]) =
                let chip = Button(Content = $"{title} {items.Length}")
                let choose index =
                    for item in filters.Children do item.Classes.Set("accent",obj.ReferenceEquals(item,chip))
                    let labels = items |> Array.map (fun f ->
                        label $"#{f.Number}  {status f.Result.Status}\n{f.Offset} · {f.Result.Length} 字节\n{f.Result.Direction} {f.Result.Summary}")
                    bind true $"帧列表 · {items.Length}/{frames.Length}" labels index (fun i ->
                        right.Content <- detail protocol items[i])
                chip.Click.Add(fun _ -> choose 0)
                filters.Children.Add chip
                choose
            let all = filter "全部" frames
            for kind,items in Array.groupBy (fun f -> f.Result.Status) frames do filter (status kind) items |> ignore
            let jump number =
                let frame = frames[number-1]
                all (number-1)
                locate frame 0 frame.Raw.Length
            rawTab.Click.Add(fun _ -> all 0)
            combinedTab.Click.Add(fun _ ->
                let labels = messages |> Array.mapi (fun i m ->
                    label $"#{i+1}  {m.Title}\n{m.Sources.Length} 个来源帧")
                bind false "重组报文" labels 0 (fun i -> right.Content <- combinedDetail jump messages[i]))
            if isIec then body.Children.Add(row [rawTab;combinedTab])
            all 0
            let split = Grid(ColumnDefinitions=ColumnDefinitions("190,*"),ColumnSpacing=10.)
            let panel = WorkspaceUi.surface right
            split.SizeChanged.Add(fun e ->
                let narrow = e.NewSize.Width<610.
                if (split.ColumnDefinitions.Count=1)<>narrow then
                    split.ColumnDefinitions <- ColumnDefinitions(if narrow then "*" else "190,*")
                    split.RowDefinitions <- RowDefinitions(if narrow then "Auto,Auto" else "Auto")
                    list.MaxHeight <- if narrow then 150. else 480.
                    Grid.SetColumn(panel,if narrow then 0 else 1)
                    Grid.SetRow(panel,if narrow then 1 else 0))
            Grid.SetColumn(panel,1)
            split.Children.Add(stack [listTitle;list])
            split.Children.Add panel
            body.Children.Add filters
            body.Children.Add split
            empty.IsVisible <- false
    let parse () =
        match selected() with
        | None -> ()
        | Some parser ->
            invalidate()
            clear()
            let c = new CancellationTokenSource()
            job <- Some c
            notice.Text <- "解析中…"
            let text = string input.Text
            let options = edits |> List.map (fun (key,box) -> key,string box.Text) |> Map.ofList
            let token = c.Token
            let source = inputMode()
            let work = Task.Run(fun () -> Analysis.runWith source parser options token text)
            workers.Add work
            task {
                try
                    try
                        let! report = work
                        if not token.IsCancellationRequested then
                            render (parser.Id="iec46" || parser.Id="iec47") parser.Title report
                    with :? OperationCanceledException when token.IsCancellationRequested -> ()
                finally
                    workers.Remove work |> ignore
                    if not token.IsCancellationRequested then job <- None
                    c.Dispose()
            } |> ignore
    let root =
        let run = button "解析" parse |> accent
        let reset = button "清空输入" (fun () ->
            input.Text <- ""
            for _,box in edits do box.Text <- ""
            invalidate()
            clear())
        let controls = WorkspaceUi.commandLine (row [reset;count]) (row [label "Ctrl+Enter";run])
        let pickers = WrapPanel()
        pickers.Children.Add(row [label "解析协议";picker])
        pickers.Children.Add(row [label "输入模式";mode])
        let card = stack [pickers;input;pattern;optionsView;controls]
        let page = stack [
            row [WorkspaceUi.title "协议解析";label "离线解析 · 不连接设备"]
            WorkspaceUi.surface card
            notice;empty;body
            Expander(Header="解析器与插件",Content=directory,HorizontalAlignment=HorizontalAlignment.Stretch)]
        ScrollViewer(Content=page,Padding=Thickness(12.))
    do
        applyOptions <- parse
        input.PropertyChanged.Add(fun e ->
            if e.Property=TextBox.TextProperty then
                invalidate()
                if edits |> List.exists (fun (_,box) -> box.PasswordChar='●' && not (String.IsNullOrEmpty box.Text)) then
                    for _,box in edits do box.Text <- ""
                    clear()
                updateCount())
        mode.SelectionChanged.Add(fun _ ->
            pattern.IsVisible <- mode.SelectedIndex=2
            invalidate()
            clear()
            updateCount())
        pattern.PropertyChanged.Add(fun e ->
            if e.Property=TextBox.TextProperty then invalidate(); clear(); updateCount())
        input.AddHandler(InputElement.KeyDownEvent,(fun _ e ->
            if e.Key=Key.Enter && e.KeyModifiers=KeyModifiers.Control then e.Handled <- true; parse()),
            Interactivity.RoutingStrategies.Tunnel)
        picker.SelectionChanged.Add(fun _ -> if not refreshing then showOptions())
    member _.Reload() =
        let previous = selected()
        refreshing <- true
        parsers <- registry.Available(AnalyzerPoint.Page,AnalyzerPoint.Parsers) |> Array.sortBy (fun (owner,p) -> owner<>AnalyzerPoint.Page,p.Id)
        directory.Children.Clear()
        picker.ItemsSource <- [|for owner,p in parsers do
                                    let source = if owner=AnalyzerPoint.Page then "内置" else owner
                                    let kind = if p.ProducesXml then "逐帧 XML" else "字段列表"
                                    directory.Children.Add(label $"{p.Id} · {p.Title} · {source} · v{p.MinVersion}–{p.MaxVersion} · {kind} · 已启用")
                                    yield p.Title|]
        picker.SelectedIndex <- parsers |> Array.tryFindIndex (fun (_,p) -> Some p.Id=Option.map _.Id previous) |> Option.defaultValue 0
        refreshing <- false
        match previous,selected() with
        | Some a,Some b when obj.ReferenceEquals(a,b) -> ()
        | _ ->
            stop()
            showOptions()
    member _.Root = root
    member _.Cancel() = stop()

type AnalyzerPlugin(clipboard:Control -> IClipboard) =
    new() = AnalyzerPlugin(fun control -> (TopLevel.GetTopLevel control).Clipboard)
    interface IDesktopPlugin with
        member _.Activate reg =
            let parsers = reg :?> IParserRegistry
            let page = lazy (AnalyzerPage(parsers,clipboard))
            let changed () = if page.IsValueCreated then page.Value.Reload()
            parsers.Publish(AnalyzerPoint.Page,AnalyzerPoint.Parsers,AnalyzerPoint.Version,changed)
            parsers.Register Read645.parser
            parsers.Register ReadIec.hdlc
            parsers.Register ReadIec.wrapper
            reg.Own { new IDisposable with member _.Dispose() = if page.IsValueCreated then page.Value.Cancel() }
            PageDocumentation.describe reg AnalyzerPoint.Page "离线拆分报文并查看字段列表和逐帧 XML"
            reg.Page {Id=AnalyzerPoint.Page;Title="协议解析";Create=fun () -> page.Value.Reload(); page.Value.Root}
