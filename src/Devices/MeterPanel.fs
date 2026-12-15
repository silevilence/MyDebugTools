namespace MyDebugTools.Devices.Meter

open System
open System.IO
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Platform.Storage
open Avalonia.Threading
open MyDebugTools.Contracts
open MyDebugTools.Devices
open MyDebugTools.Devices.Ui

module MeterPanel =
    let private label text = TextBlock(Text=text,VerticalAlignment=VerticalAlignment.Center)
    let private input name width value =
        let b = TextBox(Text=value,Width=width,MinWidth=0.,PlaceholderText=name)
        AutomationProperties.SetName(b,name)
        b
    let private choice name (items:string[]) index =
        let c = ComboBox(ItemsSource=items,SelectedIndex=index,PlaceholderText=name)
        AutomationProperties.SetName(c,name)
        c
    let private action (title:string) f =
        let b = Button.create [Button.content title;Button.padding (9.,4.)] |> VirtualDom.create :?> Button
        b.Click.Add(fun _ -> f())
        b

    let private settings (meter:Meter) (available:unit -> MeterProtocol[]) report =
        let o = meter.Options
        let dialog = Window(Title="电表设置",Width=740.,Height=515.,MinWidth=530.,MinHeight=345.,
                            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false)
        let tabs = TabControl()
        let feedback = IecEditor.label ""
        AutomationProperties.SetLiveSetting(feedback,AutomationLiveSetting.Polite)
        let message text =
            feedback.Text <- text
            feedback.IsVisible <- not (String.IsNullOrEmpty text)
        let running = meter.Running
        let address = input "表号" 149. o.Address
        let ticking = CheckBox(Content="自动走时",IsChecked=Nullable(o.ClockEpoch<>0L))
        let hdlc = input "HDLC 服务端地址" 124. (string o.Iec.Address)
        let port = input "Wrapper 服务端口" 96. (string o.Iec.Port)
        let order = choice "数值字节序" [|"小端（低字节在前）";"大端（高字节在前）"|] (if o.LittleEndian then 0 else 1)
        ToolTip.SetTip(order,"只改变每个数值的字节顺序，不影响表号、数据标识和字段顺序。")
        let fe = CheckBox(Content="接受带 FE 前缀的报文",IsChecked=Nullable o.AllowFE)
        ToolTip.SetTip(fe,"勾选后，645 报文有无 FE 前缀都能接收。取消勾选后，电表会忽略带 FE 前缀的报文。")
        let verify = CheckBox(Content="写入时校验密码",IsChecked=Nullable o.RequirePassword)
        let password = input "写入权限和密码" 112. o.Password
        password.PasswordChar <- '●'
        let protocols = WrapPanel()
        // Keep only display data. A closed dialog can outlive a reloaded protocol plugin.
        let current = available() |> Array.map (fun p -> p.Id,p.Title)
        let missing =
            o.Enabled |> Array.filter (fun id -> current |> Array.exists (fst >> (=) id) |> not)
                      |> Array.map (fun id -> id,id+"（不可用）")
        let checks =
            Array.append current missing
            |> Array.map (fun (id,title) ->
                let c = CheckBox(Content=title,IsChecked=Nullable(Array.contains id o.Enabled),Margin=Thickness(0.,0.,14.,0.))
                protocols.Children.Add c
                id,c)
        let enabled () = [|for id,c in checks do if c.IsChecked.GetValueOrDefault() then id|]
        let hdlcRow = row [label "HDLC 服务端地址";hdlc]
        let portRow = row [label "Wrapper 服务端口";port]
        let network = IecEditor.hint "这里填的是 IEC 报文中的地址和端口。TCP 或 UDP 端口请到“通信与协议”中设置。"
        let passwordRow = row [label "权限和密码";password;IecEditor.hint "填 8 位十六进制数，前 2 位是权限，后 6 位是密码。设置文件会明文保存，请只用测试密码。"]
        let legacy = stack [row [label "645 数值字节序";order;fe;verify];passwordRow]
        let clock = IecEditor.hint "请先添加日期及周次（04000101）和时间（04000102）。关闭设备后时钟也会继续走。"
        let update () =
            let active id = Array.contains id (enabled())
            hdlcRow.IsVisible <- active "iec46"
            portRow.IsVisible <- active "iec47"
            network.IsVisible <- hdlcRow.IsVisible || portRow.IsVisible
            legacy.IsVisible <- active "dlt645.2007"
            passwordRow.IsVisible <- verify.IsChecked.GetValueOrDefault()
            clock.IsVisible <- ticking.IsChecked.GetValueOrDefault()
        for c in [yield! Array.map snd checks;verify;ticking] do c.IsCheckedChanged.Add(fun _ -> update())
        update()
        let general = stack [
            row [label "表号";address;IecEditor.hint "填 1 至 12 位数字，左侧自动补零。";ticking]
            clock
            label "通信协议（可多选）";protocols
            row [hdlcRow;portRow];network;legacy]
        general.IsEnabled <- not running
        let masterPanel,masters = IecEditor.masters meter message
        let mappingPanel,mappings = IecEditor.mappings meter message
        let accessPanel,rules = IecEditor.permissions meter message
        let methodPanel,methods = IecEditor.methods meter message
        let pages = [|"基本设置",general;"主站登录",masterPanel;"OBIS 映射",mappingPanel;"读写权限",accessPanel;"方法调用",methodPanel|]
        tabs.ItemsSource <- pages |> Array.map (fun (title,form) ->
            form.Margin <- Thickness(0.,10.,14.,8.)
            TabItem(Header=title,FontSize=16.,Content=ScrollViewer(Content=form)))
        tabs.SelectedIndex <- 0
        let guide () =
            if running then message "设备正在运行。要修改设置，请先关闭设备。"
            elif tabs.SelectedIndex>0 && not network.IsVisible then message "请在“基本设置”勾选 HDLC 或 Wrapper，让主站通过 IEC 访问电表。"
            else message "点“应用设置”保存所有页面的修改。"
        tabs.SelectionChanged.Add(fun e -> if e.Source=tabs then guide())
        for _,c in checks do c.IsCheckedChanged.Add(fun _ -> guide())
        let read index f =
            try f()
            with _ ->
                tabs.SelectedIndex <- index
                reraise()
        let apply () =
            try
                let selected = enabled()
                let active id = Array.contains id selected
                let masterValues = read 1 masters
                let mappingValues = read 2 mappings
                let ruleValues = read 3 rules
                let methodValues = read 4 methods
                let options = read 0 (fun () ->
                    if not (available() |> Array.exists (fun p -> active p.Id)) then invalidOp "请至少选择一种可用的通信协议。"
                    let verifyWrite = if legacy.IsVisible then verify.IsChecked.GetValueOrDefault() else o.RequirePassword
                    let iec =
                        {Methods=methodValues;Masters=masterValues;Rules=ruleValues;Mappings=mappingValues
                         Address=if active "iec46" then Config.number "HDLC 服务端地址" 1 268435455 hdlc.Text else o.Iec.Address
                         Port=if active "iec47" then Config.number "Wrapper 服务端口" 1 65535 port.Text else o.Iec.Port}
                    MeterConfig.validate {
                        ClockEpoch=(if ticking.IsChecked.GetValueOrDefault() then 1L else 0L)
                        Iec=iec;Address=address.Text;Enabled=selected
                        LittleEndian=if legacy.IsVisible then order.SelectedIndex=0 else o.LittleEndian
                        AllowFE=if legacy.IsVisible then fe.IsChecked.GetValueOrDefault() else o.AllowFE
                        RequirePassword=verifyWrite
                        Password=if legacy.IsVisible && verifyWrite then password.Text else o.Password })
                meter.Configure options
                dialog.Close()
                report (if meter.Error="" then "已应用电表设置" else meter.Error)
            with e -> message e.Message
        let close = button (if running then "关闭" else "取消") dialog.Close
        close.IsCancel <- true
        let buttons = StackPanel(Orientation=Orientation.Horizontal,Spacing=8.,HorizontalAlignment=HorizontalAlignment.Right)
        if not running then
            let save = button "应用设置" apply
            save.Classes.Add "accent"
            buttons.Children.Add save
        buttons.Children.Add close
        let footer = Grid(ColumnDefinitions=ColumnDefinitions("*,Auto"),ColumnSpacing=12.,Margin=Thickness(0.,10.,0.,0.))
        Grid.SetColumn(buttons,1)
        footer.Children.Add feedback
        footer.Children.Add buttons
        let layout = DockPanel(Margin=Thickness(18.,8.,18.,16.))
        DockPanel.SetDock(footer,Dock.Bottom)
        layout.Children.Add footer
        layout.Children.Add tabs
        dialog.Content <- layout
        guide()
        dialog

    let private overview (meter:Meter) (available:unit -> MeterProtocol[]) report =
        let summary = IecEditor.label ""
        let diagnostic = IecEditor.label ""
        let toggle = Button(Content="电表设置")
        toggle.Click.Add(fun _ ->
            match TopLevel.GetTopLevel toggle with
            | :? Window as owner -> (settings meter available report).ShowDialog(owner) |> ignore
            | _ -> ())
        let mutable previous = None
        let refresh () =
            let saved = meter.Options
            let current = available() |> Array.map (fun p -> p.Id,p.Title)
            if previous<>Some (saved,current) then
                previous <- Some (saved,current)
                let names = saved.Enabled |> Array.map (fun id ->
                    match current |> Array.tryFind (fst >> (=) id) with
                    | Some (_,title) when id="dlt645.2007" -> title+(if saved.LittleEndian then "（小端）" else "（大端）")
                    | Some (_,title) -> title
                    | None -> id+"（不可用）")
                let protocols = String.concat "、" names
                let credentials =
                    if saved.Iec.Masters |> Array.exists Access.missing then " · 请在“主站登录”补填密码或密钥"
                    else ""
                summary.Text <- $"表号 {saved.Address}   ·   {protocols}{credentials}"
            diagnostic.Text <- meter.Diagnostic
            diagnostic.IsVisible <- not (String.IsNullOrEmpty diagnostic.Text)
        let grid = Grid(ColumnDefinitions=ColumnDefinitions("Auto,*"),ColumnSpacing=10.,Margin=Thickness(0.,0.,0.,6.))
        let info = stack [summary;diagnostic]
        info.Spacing <- 3.
        Grid.SetColumn(info,1)
        grid.Children.Add toggle
        grid.Children.Add info
        grid,refresh

    let private editor (meter:Meter) report =
        let box = StackPanel(IsVisible=(meter.Rows.Length=0))
        let id = input "数据标识" 120. ""
        id.PlaceholderText <- "8 位十六进制"
        let existing = IecEditor.hint "此标识已在表中，保存后会更新它的名称、字段和当前值。"
        let name = input "标识名称" 196. ""
        name.PlaceholderText <- "名称（选填）"
        let preset = choice "选择常用标识" (Values.catalog |> Array.map (fun r -> r.Id+"  "+r.Name)) -1
        preset.Width <- 206.
        let fields = StackPanel()
        let help = IecEditor.label "报文中的字段按从上到下的顺序排列。"
        help.Opacity <- 0.72
        let inputs = ResizeArray<unit -> string*string>()
        let mutable loading = false
        let values () = inputs |> Seq.map (fun read -> read()) |> Seq.toArray
        let rec render (items:(string*string)[]) =
            fields.Children.Clear()
            inputs.Clear()
            help.IsVisible <- items.Length>1
            for i,(kind,text) in Array.indexed items do
                let number = i+1
                let types = Array.append Values.choices [|"自定义"|]
                let index = Array.tryFindIndex ((=) kind) types |> Option.defaultValue (types.Length-1)
                let picker = choice $"字段类型 {number}" types index
                ToolTip.SetTip(picker,"BCD4.2 占 4 字节，保留 2 位小数。SBCD 可表示负数。Hex 按原始字节收发。")
                let custom = input $"自定义类型 {number}" 124. kind
                ToolTip.SetTip(custom,"例如 BCD5.3 表示 5 字节、3 位小数，Hex6 表示 6 个原始字节。")
                custom.IsVisible <- (index=types.Length-1)
                let value = input $"字段值 {number}" 155. text
                let readType () = if custom.IsVisible then custom.Text else string picker.SelectedItem
                inputs.Add(fun () -> readType(),value.Text)
                picker.SelectionChanged.Add(fun _ ->
                    custom.IsVisible <- picker.SelectedIndex=types.Length-1
                    if not custom.IsVisible && (value.Text="" || value.Text |> Seq.forall ((=) '0')) then
                        value.Text <- Values.zero (readType()))
                let remove = action "移除字段" (fun () -> values() |> Array.removeAt i |> render)
                remove.IsVisible <- items.Length>1
                let more = action "添加字段" (fun () -> Array.append (values()) [|"UInt16","0"|] |> render)
                more.IsVisible <- (number=items.Length)
                let caption = if items.Length=1 then "数据类型" else $"字段 {number}"
                fields.Children.Add(row [label caption;picker;custom;label "模拟值";value;remove;more])
        let show (r:Reading) =
            box.IsVisible <- true
            loading <- true
            id.Text <- r.Id
            name.Text <- r.Name
            render (Array.zip r.Types r.Values)
            loading <- false
        let reset () =
            name.Text <- ""
            render [|"BCD4.2","0"|]
        let lookup () =
            let key = (string id.Text).Trim().ToUpperInvariant()
            match meter.Find key |> Option.orElseWith (fun () -> Values.standard key) with
            | Some r -> show r
            | None -> ()
        id.PropertyChanged.Add(fun e ->
            if e.Property=TextBox.TextProperty && not loading then lookup())
        preset.SelectionChanged.Add(fun _ ->
            if preset.SelectedIndex>=0 then
                let r = Values.catalog[preset.SelectedIndex]
                show (meter.Find r.Id |> Option.defaultValue r)
                preset.SelectedIndex <- -1)
        let save () =
            try
                let key = Values.identifier id.Text
                let types,data = values() |> Array.unzip
                meter.Set {Id=key;Name=string name.Text;Types=types;Values=data}
                box.IsVisible <- false
                report $"已保存标识 {key}"
            with e -> report e.Message
        let commit = action "添加到标识表" save
        let add = action "添加标识" (fun () ->
            id.Text <- ""
            reset()
            box.IsVisible <- true
            id.Focus() |> ignore)
        let cancel = action "取消编辑" (fun () -> box.IsVisible <- false;report "")
        let refreshEditor () =
            add.IsVisible <- not box.IsVisible
            if box.IsVisible then
                let key = (string id.Text).Trim().ToUpperInvariant()
                existing.IsVisible <- (meter.Find key).IsSome
                commit.Content <- if existing.IsVisible then "保存修改" else "添加到标识表"
        id.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then refreshEditor())
        reset()
        box.Children.Add(row [label "数据标识";id;preset;label "名称";name])
        box.Children.Add(existing)
        box.Children.Add(fields)
        box.Children.Add(row [commit;cancel;help])
        box,show,add,refreshEditor

    let private chart (meter:Meter) =
        let trend = Modbus.Trend()
        let title = label ""
        let stats = label ""
        stats.FontSize <- 12.
        let seconds = [|30;60;300|]
        let range = choice "曲线时长" [|"30 秒";"1 分钟";"5 分钟"|] (Array.findIndex ((=) meter.Seconds) seconds)
        let picker = choice "曲线显示的字段" [||] -1
        let mutable target = ""
        let mutable updating = false
        let mutable folded = false
        let toggle = action "收起曲线" (fun () -> folded <- not folded)
        let panel = Grid(RowDefinitions=RowDefinitions("Auto,*"))
        panel.Children.Add(row [toggle;title;picker;range;stats])
        Grid.SetRow(trend.Control,1)
        panel.Children.Add trend.Control
        range.SelectionChanged.Add(fun _ -> if range.SelectedIndex>=0 then meter.Seconds <- seconds[range.SelectedIndex])
        picker.SelectionChanged.Add(fun _ ->
            if not updating && picker.SelectedIndex>=0 then meter.Watch(target,picker.SelectedIndex))
        let refresh () =
            match meter.Trace() with
            | None -> panel.IsVisible <- false
            | Some(r,index,samples) ->
                panel.IsVisible <- true
                let names = r.Types |> Array.mapi (fun i kind -> $"字段 {i+1} · {kind}")
                updating <- true
                if target<>r.Id || (picker.ItemsSource :?> string[])<>names then picker.ItemsSource <- names
                target <- r.Id
                picker.SelectedIndex <- index
                updating <- false
                picker.IsVisible <- r.Types.Length>1
                let caption = if r.Name=r.Id then r.Id else $"{r.Name} [{r.Id}]"
                title.Text <- $"{caption}  ·  当前值 {r.Values[index]}"
                toggle.Content <- if folded then "展开曲线" else "收起曲线"
                trend.Control.IsVisible <- not folded && samples.Length>0
                range.IsVisible <- trend.Control.IsVisible
                stats.IsVisible <- not folded
                if samples.Length=0 then stats.Text <- "Hex 字段只显示原始字节。要查看曲线，请选择数值类型。"
                elif not folded then
                    let data = Array.map snd samples
                    stats.Text <- $"最小 {Array.min data:G8}    最大 {Array.max data:G8}    变化 {samples.Length-2} 次"
                    trend.Plot(meter.Seconds,samples)
        panel,refresh

    let create (meter:Meter) available =
        let panel = Grid(RowDefinitions=RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"))
        let feedback = TextBlock(TextWrapping=TextWrapping.Wrap,FontSize=13.,VerticalAlignment=VerticalAlignment.Center)
        let mutable reported = 0L
        let report msg =
            feedback.Text <- msg
            reported <- Environment.TickCount64
        let summary,refreshSettings = overview meter available report
        let edit,show,add,refreshEditor = editor meter report
        let graph,refreshGraph = chart meter
        let table = StackPanel(Spacing=3.)
        let listing = SelectableTextBlock(TextWrapping=TextWrapping.Wrap,LineHeight=24.)
        let directory = stack [IecEditor.hint "主站按 OBIS 读取数据。选中下方文字可复制，新增映射请打开“电表设置”。";listing]
        let scroll = ScrollViewer(Content=table,MinHeight=100.,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto)
        let listObjects = Button(Content="OBIS 目录")
        let showDirectory visible =
            if visible then listing.Text <- Cosem.describe meter
            scroll.Content <- if visible then directory else table
            scroll.HorizontalScrollBarVisibility <- if visible then ScrollBarVisibility.Disabled else ScrollBarVisibility.Auto
            scroll.Offset <- Vector.Zero
            listObjects.Content <- if visible then "返回标识表" else "OBIS 目录"
        listObjects.Click.Add(fun _ -> showDirectory (scroll.Content<>directory))
        let confirm = ContentControl()
        let ask text caption apply =
            let close () = confirm.Content <- null
            let accept = action caption (fun () ->
                try apply();close()
                with e -> report e.Message)
            confirm.Content <- row [TextBlock(Text=text,TextWrapping=TextWrapping.Wrap);accept;action "取消" close]
        let import () = task {
            try
                let! files = (TopLevel.GetTopLevel panel).StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title="导入标识表"))
                if files.Count>0 then
                    use! stream = files[0].OpenReadAsync()
                    use reader = new StreamReader(stream)
                    let! json = reader.ReadToEndAsync()
                    let replacement = MeterConfig.parseTable json
                    let count = replacement.Count
                    let missing =
                        meter.Options.Iec.Mappings |> Array.choose (fun m ->
                            match replacement.TryGetValue m.Source with
                            | true,r when Array.tryItem m.Field r.Types=Some m.Kind -> None
                            | _ -> Some m.Ln)
                    let impact = if missing.Length=0 then "" else "以下 OBIS 将无法读取数据。"+String.concat "、" missing+"。"
                    let draft = if edit.IsVisible then "未保存的标识修改会丢失。" else ""
                    ask $"{draft}{impact}导入这 {count} 个标识会替换现有的全部标识和值，并清空曲线历史。继续导入吗？" "替换并导入" (fun () ->
                        meter.Import json
                        showDirectory false
                        edit.IsVisible <- false
                        report $"已导入 {count} 个标识")
            with e -> report ("无法导入标识表。" + e.Message)
        }
        let load = action "导入标识表" (fun () -> import() |> ignore)
        let export = action "导出标识表" (fun () -> saveFile panel "meter-values.json" meter.Export report |> ignore)
        let count = label ""
        let mutable revision = -1L
        let mutable previous : Reading[] = [||]
        let texts = ResizeArray<TextBlock>()
        let cells (items:Control list) =
            let grid = Grid(ColumnDefinitions=ColumnDefinitions("95,1.5*,*,*,Auto"),MinWidth=610.)
            for item in items do
                Grid.SetColumn(item,grid.Children.Count)
                grid.Children.Add item
            grid
        let cell text =
            let block = label text
            block.TextTrimming <- TextTrimming.CharacterEllipsis
            ToolTip.SetTip(block,text)
            block
        let render () =
            revision <- meter.Revision
            if scroll.Content=directory then listing.Text <- Cosem.describe meter
            let rows = meter.Rows
            count.Text <- $"共 {rows.Length} 个标识"
            count.IsVisible <- rows.Length>0
            let content (r:Reading) = String.concat "  |  " r.Values
            if table.Children.Count=0 || rows.Length<>previous.Length || Array.exists2 (fun (a:Reading) (b:Reading) -> a.Id<>b.Id || a.Name<>b.Name || a.Types<>b.Types) rows previous then
                table.Children.Clear()
                texts.Clear()
                if rows.Length=0 then
                    table.Children.Add(label "还没有数据标识。试试输入 00000000，添加“当前组合有功总电能”。")
                else
                    table.Children.Add(cells [label "数据标识";label "名称";label "字段类型";label "当前值";TextBlock(Width=176.)])
                    for r in rows do
                        let id = r.Id
                        let value = cell (content r)
                        texts.Add value
                        let modify = action "编辑" (fun () ->
                            if edit.IsVisible then report "请先保存当前标识，或点“取消编辑”再切换。"
                            else
                                report ""
                                meter.Find id |> Option.iter show)
                        let watch = action "曲线" (fun () ->
                            let index = r.Types |> Array.tryFindIndex (fun t -> not (t.StartsWith("Hex",StringComparison.Ordinal))) |> Option.defaultValue 0
                            meter.Watch(id,index)
                            refreshGraph())
                        AutomationProperties.SetName(watch,"查看曲线 "+id)
                        let remove = action "删除" (fun () ->
                            let affected =
                                [for m in Cosem.all meter do if m.Source=id then m.Ln
                                 for op in meter.Options.Iec.Methods do if op.Source=id then $"{op.Ln} 方法 {op.Number}"]
                            let warning = if affected.IsEmpty then "" else "删除后将无法使用 "+String.concat "、" affected+"。"
                            ask $"{warning}删除标识 {id} 和它的当前值？" "确认删除" (fun () ->
                                meter.Remove id
                                report $"已删除标识 {id}"))
                        AutomationProperties.SetName(remove,"删除标识 "+id)
                        AutomationProperties.SetName(modify,"编辑标识 "+id)
                        let actions = StackPanel(Orientation=Orientation.Horizontal,Spacing=4.,Width=176.)
                        for b in [modify;watch;remove] do actions.Children.Add b
                        table.Children.Add(cells [label id;cell r.Name;cell (String.concat " + " r.Types);value;actions])
            else
                for i in 0..rows.Length-1 do
                    if rows[i].Values<>previous[i].Values then
                        texts[i].Text <- content rows[i]
                        ToolTip.SetTip(texts[i],texts[i].Text)
            previous <- rows

        panel.RowDefinitions[4].MinHeight <- 102.
        add.Click.Add(fun _ -> showDirectory false)
        for c in [summary :> Control;row [add;load;export;listObjects;count;feedback];edit;confirm;scroll;graph] do
            Grid.SetRow(c,panel.Children.Count)
            panel.Children.Add c
        let refresh () =
            refreshEditor()
            refreshSettings()
            if revision<>meter.Revision then render()
            if meter.Error<>"" then report meter.Error
            elif Environment.TickCount64-reported>5000L && feedback.Text<>null && feedback.Text.StartsWith("已",StringComparison.Ordinal) then
                feedback.Text <- ""
            refreshGraph()
        let timer = DispatcherTimer(Interval=TimeSpan.FromMilliseconds 250.)
        timer.Tick.Add(fun _ -> refresh())
        panel.AttachedToVisualTree.Add(fun _ -> refresh();timer.Start())
        panel.DetachedFromVisualTree.Add(fun _ -> timer.Stop())
        refresh()
        panel :> Control
