namespace MyDebugTools.Devices.Modbus

open System
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Input.Platform
open Avalonia.Controls.Primitives
open Avalonia.Media
open Avalonia.Threading

module RegisterPanel =
    let private row (items:Control list) =
        let wrap = WrapPanel()
        for item in items do
            item.Margin <- Thickness(0.,0.,7.,4.)
            item.VerticalAlignment <- VerticalAlignment.Center
            wrap.Children.Add item
        wrap

    let private button (title:string) =
        Button.create [ Button.content title; Button.padding (8.,4.) ] |> VirtualDom.create :?> Button

    let private input name width text =
        let field = TextBox(Text=text,Width=width,MinWidth=0.)
        AutomationProperties.SetName(field,name)
        field

    let private choice name (items:string[]) index =
        let picker = ComboBox(ItemsSource=items,SelectedIndex=index,MinWidth=78.)
        AutomationProperties.SetName(picker,name)
        picker

    let private enter (field:TextBox) action =
        field.KeyDown.Add(fun e ->
            if e.Key=Key.Enter then
                action()
                e.Handled <- true)

    let private parse name low high (text:string) =
        match Int32.TryParse text with
        | true,n when n>=low && n<=high -> n
        | _ -> invalidOp $"{name}须在 {low} 到 {high} 之间"

    let create (bank:Registers) =
        let initial = bank.Editing
        let station = input "Modbus 站号" 50. (string bank.Station)
        let area = choice "Modbus 数据区" Area.names (initial.Area-1)
        let filter = choice "显示范围" [|"全部地址";"仅已定义";"仅非零值"|] 0
        let search = input "搜索名称" 120. ""
        search.PlaceholderText <- "搜索名称"
        let address = input "寄存器地址" 72. (string initial.Address)
        let jump = button "定位"
        let feedback = TextBlock(IsVisible=false,TextWrapping=TextWrapping.Wrap,FontSize=13.)
        let report msg =
            feedback.Text <- msg
            feedback.IsVisible <- not (String.IsNullOrEmpty msg)
        let table = RegisterGrid(bank,report)
        let viewport = ScrollViewer(Content=table.Control,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                                    VerticalScrollBarVisibility=ScrollBarVisibility.Disabled)
        let panel = Grid(RowDefinitions=RowDefinitions("Auto,Auto,Auto,Auto,*,6,136"))
        let attempt f =
            report ""
            try f()
            with e -> report e.Message
        let selected () =
            let items = table.Selection
            if items.Length=0 then invalidOp "请先选择寄存器"
            items
        let changeFilter () =
            if area.SelectedIndex>=0 && filter.SelectedIndex>=0 then
                table.Filter(area.SelectedIndex+1,filter.SelectedIndex,search.Text)
        let setStation () =
            attempt (fun () -> bank.SetStation(parse "站号" 1 247 station.Text))
            station.Text <- string bank.Station
        let locate () =
            attempt (fun () ->
                let addr = parse "地址" 0 65535 address.Text
                filter.SelectedIndex <- 0
                search.Text <- ""
                table.Locate addr
                address.Text <- string bank.Editing.Address)
        enter station setStation
        station.LostFocus.Add(fun _ -> setStation())
        enter address locate
        jump.Click.Add(fun _ -> locate())
        area.SelectionChanged.Add(fun _ ->
            if area.SelectedIndex>=0 then
                bank.Select(area.SelectedIndex+1,bank.Editing.Address)
                changeFilter()
                address.Text <- string bank.Editing.Address)
        filter.SelectionChanged.Add(fun _ -> changeFilter())
        search.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then changeFilter())
        let nav = row [TextBlock(Text="站号");station;area;filter;search;TextBlock(Text="地址");address;jump]

        let bulk,copy,paste,reset = button "批量修改",button "复制行",button "粘贴",button "恢复默认"
        let toolbar = row [bulk;copy;paste;reset;table.Status]
        let overlay = StackPanel(IsVisible=false,Spacing=4.)
        let finish () =
            overlay.Children.Clear()
            overlay.IsVisible <- false
            for c in [nav :> Control;toolbar;viewport] do c.IsEnabled <- true
        let confirm title (fields:Control list) caption action =
            report ""
            overlay.Children.Clear()
            let apply,cancel = button caption,button "取消"
            overlay.Children.Add(TextBlock(Text=title,TextWrapping=TextWrapping.Wrap,FontWeight=FontWeight.SemiBold))
            for field in fields do overlay.Children.Add field
            overlay.Children.Add(row [apply;cancel])
            overlay.IsVisible <- true
            for c in [nav :> Control;toolbar;viewport] do c.IsEnabled <- false
            cancel.Click.Add(fun _ -> report "";finish())
            apply.Click.Add(fun _ ->
                attempt (fun () ->
                    action()
                    finish()
                    table.Reload()))
        let batch () =
            let items = selected()
            let first = items[0]
            let individual = table.Count=0
            let count = input "连续定义数量" 77. (string items.Length)
            count.IsEnabled <- individual
            let name = input "名称前缀" 135. ""
            name.PlaceholderText <- "保留名称"
            let value = input "批量写入值" 132. ""
            value.PlaceholderText <- "保留原值"
            let keep options = Array.append [|"不变"|] options
            let format = choice "批量类型" (keep RegisterValue.formats) 0
            let order = choice "批量字节顺序" (keep RegisterValue.orders) 0
            let span = TextBlock(TextWrapping=TextWrapping.Wrap,Opacity=0.85)
            let targets () =
                let adjust (t:Target) =
                    let f = if format.SelectedIndex=0 then t.Format else format.SelectedIndex-1
                    let o = if order.SelectedIndex=0 then t.Order else order.SelectedIndex-1
                    {t with Format=f;Order=if f<3 then 0 else o}
                if not individual then items |> Array.map adjust
                else
                    let n = parse "数量" 1 65536 count.Text
                    let mutable cursor = first.Address
                    Array.init n (fun _ ->
                        let t = bank.Resolve(first.Area,cursor) |> adjust
                        if t.Address<>cursor || not (RegisterValue.valid t) then invalidOp $"地址 {cursor} 重叠或越界"
                        cursor <- cursor+RegisterValue.width t
                        t)
            let preview () =
                try
                    let plan = targets()
                    let last = Array.last plan
                    let words = plan |> Array.sumBy RegisterValue.width
                    span.Text <- $"地址 {first.Address} 至 {last.Address+RegisterValue.width last-1}  ·  共 {plan.Length} 项，占 {words} 个地址。名称自动加序号，写入值留空可保留原值。"
                with e -> span.Text <- e.Message
            count.TextChanged.Add(fun _ -> preview())
            format.SelectionChanged.Add(fun _ -> preview())
            preview()
            let controls = row [
                TextBlock(Text="数量"); count
                if first.Area>2 then
                    TextBlock(Text="类型");format;TextBlock(Text="字节顺序");order
                TextBlock(Text="名称");name;TextBlock(Text="写入值");value ]
            let title = if individual then "从当前地址连续修改" else $"修改已勾选的 {items.Length} 项"
            confirm title [controls;span] "应用修改" (fun () ->
                let plan = targets()
                let prefix = (string name.Text).Trim()
                let data = if String.IsNullOrWhiteSpace value.Text then None else Some value.Text
                plan |> Array.mapi (fun i t ->
                    let label =
                        if prefix="" then None
                        elif plan.Length=1 then Some prefix
                        else Some $"{prefix} {i+1}"
                    {Target=t;Name=label;Value=data}) |> bank.Apply)
        bulk.Click.Add(fun _ -> attempt batch)
        reset.Click.Add(fun _ -> attempt (fun () ->
            let items = selected()
            confirm $"恢复 {items.Length} 项默认定义？将清除名称和类型，保留寄存器原始值。" [] "确认恢复" (fun () -> bank.Reset items)))
        let copyRows () = task {
            try
                let items = selected()
                do! (TopLevel.GetTopLevel panel).Clipboard.SetTextAsync(RegisterSheet.copy bank items)
                report $"已复制 {items.Length} 行，可粘贴到电子表格。"
            with e -> report e.Message
        }
        let pasteRows () = task {
            try
                let items = selected()
                let! text = (TopLevel.GetTopLevel panel).Clipboard.TryGetTextAsync()
                let edits = RegisterSheet.paste bank items text
                let last = (Array.last edits).Target
                let scope = if items.Length=1 then "从当前地址连续写入" else "按勾选顺序写入"
                confirm $"{scope} {edits.Length} 项，地址 {items[0].Address} 至 {last.Address+RegisterValue.width last-1}。"
                    [] "确认粘贴" (fun () -> bank.Apply edits)
            with e -> report e.Message
        }
        copy.Click.Add(fun _ -> copyRows() |> ignore)
        paste.Click.Add(fun _ -> pasteRows() |> ignore)
        ToolTip.SetTip(paste,"粘贴一列值或从表格复制的整行。从当前行开始写入，多选时按勾选的地址顺序对应。")
        ToolTip.SetTip(bulk,"勾选多行，或从当前地址开始连续修改。Shift 加单击可选择一段地址。")
        table.Control.KeyDown.Add(fun e ->
            if not e.Handled && e.KeyModifiers=KeyModifiers.Control && not (e.Source :? TextBox) then
                match e.Key with
                | Key.C -> copyRows() |> ignore; e.Handled <- true
                | Key.V -> pasteRows() |> ignore; e.Handled <- true
                | Key.A -> table.CheckAll(); e.Handled <- true
                | _ -> ())

        let trend = Trend()
        let seconds = [|30;60;300|]
        let range = choice "曲线时长" [|"30 秒";"1 分钟";"5 分钟"|] (Array.findIndex ((=) bank.Seconds) seconds)
        range.SelectionChanged.Add(fun _ -> if range.SelectedIndex>=0 then bank.SetSeconds seconds[range.SelectedIndex])
        let chart = Grid(RowDefinitions=RowDefinitions("Auto,*"))
        let watching = TextBlock(FontWeight=FontWeight.SemiBold,TextWrapping=TextWrapping.Wrap)
        let stats = TextBlock(Opacity=0.8,FontSize=12.)
        let toggle = button "收起曲线"
        let split = GridSplitter(Height=6.,ResizeDirection=GridResizeDirection.Rows)
        let chartRow = panel.RowDefinitions[6]
        let height,folded = bank.Chart
        let mutable saved = GridLength height
        chartRow.Height <- saved
        ToolTip.SetTip(split,"拖动调整曲线高度")
        split.Background <- SolidColorBrush(Color.Parse "#248899AA")
        split.DragCompleted.Add(fun _ -> bank.SaveChart(chartRow.ActualHeight,false))
        let refresh () =
            table.Refresh()
            let t = bank.Monitor
            let name = bank.Name t
            let title = if name="" then Area.names[t.Area-1] else name
            let order = if RegisterValue.width t=2 then " · "+RegisterSheet.order t else ""
            let current = bank.Reading t
            watching.Text <- $"{title} [{RegisterSheet.address t}]  ·  {RegisterSheet.format t}{order}  ·  当前 {current}"
            if trend.Control.IsVisible then
                let samples = bank.Trace()
                let show = RegisterValue.display t
                let finite = samples |> Array.map snd |> Array.filter Double.IsFinite
                if finite.Length=0 then stats.Text <- "暂无有效数值"
                else stats.Text <- $"最小 {show (Array.min finite)}    最大 {show (Array.max finite)}    变化 {samples.Length-2} 次"
                trend.Plot(bank.Seconds,samples,t)
            if bank.Error<>"" then report bank.Error
        panel.RowDefinitions[4].MinHeight <- 101.
        chartRow.MinHeight <- 134.
        let showChart hide =
            if hide then saved <- chartRow.Height
            for item in [trend.Control :> Control;split;range;stats] do item.IsVisible <- not hide
            toggle.Content <- if hide then "展开曲线" else "收起曲线"
            chartRow.MinHeight <- if hide then 0. else 134.
            chartRow.Height <- if hide then GridLength.Auto else saved
        showChart folded
        toggle.Click.Add(fun _ ->
            showChart trend.Control.IsVisible
            bank.SaveChart(saved.Value,not trend.Control.IsVisible)
            refresh())
        chart.Children.Add(row [toggle;watching;range;stats])
        Grid.SetRow(trend.Control,1)
        chart.Children.Add trend.Control
        for control in [nav :> Control;toolbar;overlay;feedback;viewport;split;chart] do
            Grid.SetRow(control,panel.Children.Count)
            panel.Children.Add control
        let timer = DispatcherTimer(Interval=TimeSpan.FromMilliseconds 250.)
        timer.Tick.Add(fun _ -> refresh())
        panel.AttachedToVisualTree.Add(fun _ -> refresh(); timer.Start())
        panel.DetachedFromVisualTree.Add(fun _ -> timer.Stop())
        refresh()
        panel :> Control
