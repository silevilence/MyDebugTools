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
    let named name (c:#Control) = AutomationProperties.SetName(c :> Control,name); c
    let accent (b:Button) = b.Classes.Add "accent"; b

open Display
open AnalyzerDisplay

type private AnalyzerPage(registry:IParserRegistry,clipboard:Control -> IClipboard) =
    let palette = Palette()
    let secondary = muted palette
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
    let count = secondary "支持通信日志和十六进制报文"
    let updateCount () =
        let bytes,error = Analysis.scan (string input.Text)
        count.Text <-
            match inputMode(),error with
            | InputMode.Pattern _,_ -> "按正则表达式提取"
            | InputMode.Auto,Some _ -> "解析时自动提取完整帧"
            | _,Some (_,why) -> $"{bytes.Length} 字节 · {why}"
            | _ -> $"{bytes.Length} 字节"
    let notice = label ""
    let banner = Border(Child=notice,CornerRadius=CornerRadius(6.),Padding=Thickness(10.,6.),
                        BorderThickness=Thickness(1.),IsVisible=false)
    let notify kind message =
        let tone = palette.For kind
        banner.Background <- tone.Fill
        banner.BorderBrush <- tone.Edge
        notice.Foreground <- tone.Text
        notice.Text <- message
        banner.IsVisible <- message<>""
    let empty = stack [
        WorkspaceUi.section "粘贴通信日志或报文，选择协议后解析"
        label "内置协议自动识别帧边界，忽略时间戳、串口参数和收发标记。"
        secondary "点击字段数据可定位到原始字节。IEC 报文还可查看和复制 XML。" ]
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
            notify ParseStatus.Incomplete "输入已修改，结果已过期。请重新解析。"
        else notify ParseStatus.Partial ""
    let clear () =
        body.Children.Clear()
        empty.IsVisible <- true
        body.IsEnabled <- true
        body.Opacity <- 1.
        notify ParseStatus.Partial ""
    let stop () =
        job |> Option.iter (fun c -> c.Cancel())
        job <- None
        // Only wait for the worker itself. Its continuation runs on the UI thread.
        for work in workers do
            try work.GetAwaiter().GetResult() |> ignore
            with :? OperationCanceledException -> ()
        workers.Clear()
    let defaultKey = function
        | "block" -> "000102030405060708090A0B0C0D0E0F"
        | "auth" -> "D0D1D2D3D4D5D6D7D8D9DADBDCDDDEDF"
        | _ -> ""
    let restoreKeys () =
        for key,box in edits do
            if box.PasswordChar='●' then box.Text <- defaultKey key
    let resetParameters () =
        let secure = selected() |> Option.exists Analysis.isIec
        for key,box in edits do
            box.Text <- if secure then defaultKey key else ""
    let showOptions () =
        invalidate()
        clear()
        updateCount()
        optionPanel.Children.Clear()
        let secure = selected() |> Option.exists Analysis.isIec
        edits <- [
            for parser in selected() |> Option.toList do
                for spec in parser.Options do
                    let box = TextBox(Width=230.,FontFamily=mono) |> named spec.Label
                    if spec.Secret then box.PasswordChar <- '●'
                    if secure && spec.OptionKey="title" then box.PlaceholderText <- "留空按收发方向自动选择"
                    box.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then invalidate(); clear())
                    optionPanel.Children.Add(row [label spec.Label;box])
                    yield spec.OptionKey,box ]
        optionsView.IsVisible <- not edits.IsEmpty
        optionsView.IsExpanded <- not secure
        optionsView.Header <- if secure then "受保护报文（Suite 0） · 临时测试参数" else "解析选项"
        if not edits.IsEmpty then
            if secure then
                restoreKeys()
                optionPanel.Children.Add(label "留空时从 AARQ 和 AARE 获取发送方标题。手填 16 位十六进制数优先用于全部帧。测试密钥默认 00–0F（加密）、D0–DF（认证），不保存。")
                optionPanel.Children.Add(button "恢复默认密钥" restoreKeys)
                optionPanel.Children.Add(button "应用并验证" (fun () -> applyOptions()))
            optionPanel.Children.Add(button "清除临时参数" (fun () ->
                for _,box in edits do box.Text <- ""
                if not (String.IsNullOrWhiteSpace input.Text) then applyOptions()))
    let locate (frame:LocatedFrame) start size =
        let first,last = frame.Range start size
        input.Focus() |> ignore
        input.SelectionStart <- first
        input.SelectionEnd <- last
        notify ParseStatus.Partial $"已定位 · 字节 {frame.Offset+start}–{frame.Offset+start+size-1} · 原文第 {first+1} 个字符"
    let copy text = task {
        try
            do! (clipboard input).SetTextAsync text
            notify ParseStatus.Success "已复制到剪贴板"
        with _ -> notify ParseStatus.Error "无法写入剪贴板"
    }
    let xmlPanel title (text:string) (jump:(string -> unit) option) =
        let editor = SyntaxEditor(IsReadOnly=true,FontFamily=mono,FontSize=13.,BorderThickness=Thickness(0.)) |> named title
        editor.SetLanguage ".xml"
        editor.Text <- text
        let copySelected () =
            if editor.SelectionLength=0 then notify ParseStatus.Incomplete "请在 XML 中选中要复制的文字。"
            else copy editor.SelectedText |> ignore
        let tools = row [
            heading title
            button "复制选中内容" copySelected
            for action in Option.toList jump do
                button "定位 XML 字段" (fun () ->
                    let line = editor.Document.GetLineByOffset(editor.CaretOffset)
                    action (editor.Document.GetText(line.Offset,line.Length))) ]
        stack [tools;editor]
    let detail protocol (frame:LocatedFrame) =
        let r = frame.Result
        let actions = WrapPanel()
        let raw = Button(Content="复制原文")
        let mutable warned = false
        raw.Click.Add(fun _ ->
            if r.Sensitive && not warned then
                warned <- true
                raw.Content <- "确认复制敏感原文"
                notify ParseStatus.Incomplete "原文可能含口令，请确认后复制并在分享前脱敏。"
            else
                warned <- false
                raw.Content <- "复制原文"
                copy (Analysis.hex frame.Raw) |> ignore)
        actions.Children.Add raw
        if not r.Fields.IsEmpty then actions.Children.Add(button "复制字段列表" (fun () -> copy (Analysis.copyFields r) |> ignore))
        r.Xml |> Option.iter (fun xml -> actions.Children.Add(button "复制 XML" (fun () -> copy xml |> ignore)))
        let content = StackPanel()
        let tabs = WrapPanel()
        let selectTab index =
            tabs.Children |> Seq.iteri (fun i item ->
                let tab = item :?> Button
                selectTab palette (i=index) tab
                if i=2 && not r.Problems.IsEmpty then tab.Foreground <- (palette.For r.Status).Text)
        let mutable showRaw = fun (_:int) (_:int) -> ()
        let jumpXml line =
            let attribute name =
                let m = Text.RegularExpressions.Regex.Match(line,$"\\s{name}=\"([0-9]+)\"")
                Int32.TryParse m.Groups[1].Value
            match attribute "Offset",attribute "Length" with
            | (true,at),(true,len) when len>0 && at<=r.Length-len -> showRaw at len
            | _ -> notify ParseStatus.Partial "当前行没有独立的原文字节范围。"
        let appendix = r.Xml |> Option.map (fun xml -> xmlPanel "XML" xml (Some jumpXml))
        let explain focus =
            selectTab 0
            content.Children.Clear()
            if not r.Fields.IsEmpty then content.Children.Add(tableHead palette)
            for f in r.Fields do
                let problem =
                    if r.Problems |> List.exists (fun p -> p.At<f.Start+f.Length && f.Start<p.At+p.Count) then Some r.Status
                    else None
                let pin = focus>=f.Start && focus-f.Start<f.Length
                content.Children.Add(fieldRow palette f.Name f.Data f.Note problem pin (Some (fun () -> showRaw f.Start f.Length)))
            for panel in Option.toList appendix do content.Children.Add panel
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
                if i>=start && i-start<size then
                    chip.Background <- palette.Tile
                    chip.Foreground <- palette.Ink
                bytes.Children.Add chip
            content.Children.Add(secondary "点击字节反查所属字段")
            bytes.Background <- palette.Code
            content.Children.Add bytes
        let diagnostics () =
            selectTab 2
            content.Children.Clear()
            if r.Problems.IsEmpty then content.Children.Add(label "未发现问题")
            for p in r.Problems do
                let tone = palette.For r.Status
                let text = label $"字节 {frame.Offset+p.At} · {p.Message}"
                text.Foreground <- tone.Text
                let action = button "定位字节" (fun () -> showRaw p.At p.Count)
                let line = WorkspaceUi.commandLine text action
                content.Children.Add(Border(Child=line,Background=tone.Fill,BorderBrush=tone.Edge,BorderThickness=Thickness(1.),
                                            CornerRadius=CornerRadius(6.),Padding=Thickness(10.,6.),Margin=Thickness(0.,3.)))
        tabs.Children.Add(button "解读" (fun () -> explain -1))
        tabs.Children.Add(button "原始字节" (fun () -> showRaw 0 0))
        tabs.Children.Add(button $"诊断 ({r.Problems.Length})" diagnostics)
        for panel in Option.toList appendix do
            if not r.Fields.IsEmpty then
                tabs.Children.Add(button "查看 XML" (fun () ->
                    if not (content.Children.Contains panel) then explain -1
                    Dispatcher.UIThread.Post((fun () -> panel.BringIntoView()),DispatcherPriority.Loaded)))
        for child in tabs.Children do quiet (child :?> Button) |> ignore
        for child in actions.Children do
            let b = child :?> Button
            b.FontSize <- 12.
            b.Padding <- Thickness(9.,3.)
            b.Background <- palette.Card
        actions.HorizontalAlignment <- HorizontalAlignment.Right
        if r.Fields.IsEmpty && r.Xml.IsNone then diagnostics() else explain -1
        stack [
            WorkspaceUi.section $"帧 {frame.Number} · {protocol} · {r.Direction}"
            actions
            secondary $"偏移 {frame.Offset}–{frame.Offset+r.Length-1} · {r.Length} 字节 · {summary r}"
            for origin in Option.toList frame.Log do secondary origin
            ruled palette tabs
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
            tableHead palette
            for name,data,note in IecFields.combined (Xml.Linq.XElement.Parse message.Document) do
                fieldRow palette name data note None false None
            xmlPanel "重组 XML" message.Document None ]
    let render isIec protocol (report:Report) =
        clear()
        for at,msg in Option.toList report.Error do
            notify ParseStatus.Error msg
            input.SelectionStart <- at
            input.SelectionEnd <- min (at+1) (string input.Text).Length
        let frames = report.Frames
        if frames.Length>0 then
            let total = frames |> Array.sumBy _.Result.Length
            count.Text <- $"{frames.Length} 帧 · {total} 字节"
            let filters = WrapPanel()
            let list = frameList palette |> named "帧列表"
            let right = ContentControl(HorizontalContentAlignment=HorizontalAlignment.Stretch)
            let messages = report.Reassembled
            let rawTab = Button(Content = $"原始帧 {frames.Length}")
            let combinedTab = Button(Content = $"重组报文 {messages.Length}",IsEnabled=(messages.Length>0))
            let mutable show : int -> unit = ignore
            list.SelectionChanged.Add(fun _ -> if list.SelectedIndex>=0 then show list.SelectedIndex)
            let listTitle = secondary "帧列表"
            listTitle.Margin <- Thickness(12.,8.)
            let bind raw title (items:Entry[]) index display =
                selectTab palette raw rawTab
                selectTab palette (not raw) combinedTab
                filters.IsVisible <- raw
                listTitle.Text <- title
                list.SelectedIndex <- -1
                show <- display
                list.ItemsSource <- items
                if items.Length=0 then
                    right.Content <- secondary "没有符合该状态的帧。"
                else list.SelectedIndex <- index
                if index>0 then list.ScrollIntoView(index)
            let filter kind (items:LocatedFrame[]) =
                let title = kind |> Option.map status |> Option.defaultValue "全部"
                let chip = Button(Content = $"{title} {items.Length}",FontSize=13.,Padding=Thickness(10.,4.))
                chip.Foreground <- kind |> Option.map (fun state -> (palette.For state).Text) |> Option.defaultValue palette.Text
                let choose index =
                    for item in filters.Children do selectFilter palette (obj.ReferenceEquals(item,chip)) (item :?> Button)
                    let labels = items |> Array.map (fun f ->
                        { Status=Some f.Result.Status; Title= $"帧 {f.Number} · {protocol}"
                          Meta= $"{f.Result.Direction} · 偏移 {f.Offset}–{f.Offset+f.Result.Length-1} · {f.Result.Length} 字节"
                          Summary=summary f.Result })
                    bind true $"帧列表 · 显示 {items.Length} / 共 {frames.Length}" labels index (fun i ->
                        right.Content <- detail protocol items[i])
                chip.Click.Add(fun _ -> choose 0)
                filters.Children.Add chip
                choose
            let all = filter None frames
            let groups = frames |> Array.groupBy (fun f -> f.Result.Status) |> Map.ofArray
            for kind in [ParseStatus.Success;ParseStatus.Partial;ParseStatus.Error;ParseStatus.Incomplete;ParseStatus.Unknown] do
                filter (Some kind) (Map.tryFind kind groups |> Option.defaultValue [||]) |> ignore
            let jump number =
                let frame = frames[number-1]
                all (number-1)
                locate frame 0 frame.Raw.Length
            rawTab.Click.Add(fun _ -> all 0)
            combinedTab.Click.Add(fun _ ->
                let labels = messages |> Array.mapi (fun i m ->
                    {Status=None;Title= $"报文 {i+1} · {m.Title}";Meta= $"{m.Sources.Length} 个来源帧";Summary=""})
                bind false "重组报文" labels 0 (fun i -> right.Content <- combinedDetail jump messages[i]))
            if isIec && messages.Length>0 then body.Children.Add(ruled palette (row [quiet rawTab;quiet combinedTab]))
            all 0
            let split = Grid(ColumnDefinitions=ColumnDefinitions("322,*"),ColumnSpacing=12.,RowSpacing=10.)
            let panel = WorkspaceUi.surface right
            split.SizeChanged.Add(fun e ->
                let narrow = e.NewSize.Width<830.
                if (split.ColumnDefinitions.Count=1)<>narrow then
                    split.ColumnDefinitions <- ColumnDefinitions(if narrow then "*" else "322,*")
                    split.RowDefinitions <- RowDefinitions(if narrow then "Auto,Auto" else "Auto")
                    list.MaxHeight <- if narrow then 220. else 480.
                    Grid.SetColumn(panel,if narrow then 0 else 1)
                    Grid.SetRow(panel,if narrow then 1 else 0))
            Grid.SetColumn(panel,1)
            let left = StackPanel()
            left.Children.Add(ruled palette listTitle)
            left.Children.Add list
            let listCard = WorkspaceUi.surface left
            listCard.Padding <- Thickness(0.)
            listCard.VerticalAlignment <- VerticalAlignment.Top
            listCard.ClipToBounds <- true
            split.Children.Add listCard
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
            notify ParseStatus.Partial "解析中…"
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
                            render (Analysis.isIec parser) parser.Title report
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
            resetParameters()
            invalidate()
            clear())
        let controls = WorkspaceUi.commandLine (row [reset;count]) (row [secondary "Ctrl+Enter";run])
        let pickers = WrapPanel()
        pickers.Children.Add(row [label "解析协议";picker])
        pickers.Children.Add(row [label "输入模式";mode])
        let card = stack [pickers;input;pattern;optionsView;controls]
        let page = stack [
            row [WorkspaceUi.title "协议解析";badge (palette.For ParseStatus.Success) "离线解析 · 不连接设备"]
            WorkspaceUi.surface card
            banner;empty;body
            Expander(Header="解析器与插件",Content=directory,HorizontalAlignment=HorizontalAlignment.Stretch)]
        ScrollViewer(Content=page,Padding=Thickness(12.))
    do
        palette.Follow root
        applyOptions <- parse
        input.PropertyChanged.Add(fun e ->
            if e.Property=TextBox.TextProperty then
                invalidate()
                if selected() |> Option.exists Analysis.isIec then
                    if not (String.IsNullOrWhiteSpace(string e.OldValue)) then resetParameters()
                elif edits |> List.exists (fun (_,box) -> box.PasswordChar='●' && not (String.IsNullOrEmpty box.Text)) then
                    resetParameters()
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
        picker.SelectionChanged.Add(fun _ -> if not refreshing then stop(); showOptions())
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
