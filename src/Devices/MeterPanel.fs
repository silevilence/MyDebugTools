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
        let address = input "表号" 136. o.Address
        ToolTip.SetTip(address,"输入 1 至 12 位数字，不足 12 位时在左侧补零。")
        let ticking = CheckBox(Content="自动走时",IsChecked=Nullable(o.ClockEpoch<>0L))
        let methodPanel,methods = IecEditor.methods meter report
        let masterPanel,masters = IecEditor.masters meter report
        let accessPanel,rules = IecEditor.permissions meter report
        let mappingPanel,mappings = IecEditor.mappings meter report
        let hdlc = input "HDLC 服务端地址" 105. (string o.Iec.Address)
        let port = input "Wrapper 服务端口" 84. (string o.Iec.Port)
        let order = choice "数值字节序" [|"小端（低字节在前）";"大端（高字节在前）"|] (if o.LittleEndian then 0 else 1)
        ToolTip.SetTip(order,"只改变每个数值的字节顺序，不影响表号、数据标识和字段顺序。")
        let fe = CheckBox(Content="接受带 FE 前缀的报文",IsChecked=Nullable o.AllowFE)
        ToolTip.SetTip(fe,"勾选后，645 报文有无 FE 前缀都能接收。取消勾选后，电表会忽略带 FE 前缀的报文。")
        let verify = CheckBox(Content="写入时校验密码",IsChecked=Nullable o.RequirePassword)
        let password = input "写入权限和密码" 110. o.Password
        ToolTip.SetTip(password,"例如 02000000 表示权限 02、密码 000000。设备设置会明文保存密码，请用测试密码。")
        let protocolLabel = label "通信协议"
        let locked = label "要修改电表设置，请先关闭设备。"
        let protocols = WrapPanel()
        let summary = TextBlock(TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center)
        let form = StackPanel(IsVisible=false)
        let checks = ResizeArray<string*CheckBox>()
        let mutable last : (string*string)[] option = None
        let refresh () =
            form.IsEnabled <- not meter.Running
            locked.IsVisible <- meter.Running
            password.IsEnabled <- verify.IsChecked.GetValueOrDefault()
            let current = available() |> Array.map (fun p -> p.Id,p.Title)
            let saved = meter.Options
            if last<>Some current then
                let enabled =
                    if last.IsNone then saved.Enabled
                    else [|for id,c in checks do if c.IsChecked.GetValueOrDefault() then id|]
                last <- Some current
                protocolLabel.Text <- if current.Length>1 then "通信协议（可多选）" else "通信协议"
                checks.Clear()
                protocols.Children.Clear()
                let missing =
                    enabled |> Array.filter (fun id -> current |> Array.exists (fst >> (=) id) |> not)
                            |> Array.map (fun id -> id,id+"（不可用）")
                for id,title in Array.append current missing do
                    let c = CheckBox(Content=title,IsChecked=Nullable(Array.contains id enabled),Margin=Thickness(0.,0.,14.,0.))
                    checks.Add(id,c)
                    protocols.Children.Add c
            let names =
                saved.Enabled |> Array.map (fun id ->
                    current |> Array.tryFind (fst >> (=) id) |> Option.map snd |> Option.defaultValue (id+"（不可用）"))
                |> String.concat "、"
            let endian = if saved.LittleEndian then "小端" else "大端"
            let missing = if saved.Iec.Masters |> Array.exists Access.missing then " · 请补填 IEC 凭据" else ""
            summary.Text <- $"表号 {saved.Address}   ·   {names}   ·   {endian}{missing}   {meter.Diagnostic}"
        let toggle = action "电表设置" (fun () -> form.IsVisible <- not form.IsVisible)
        let apply () =
            try
                let enabled = [|for id,c in checks do if c.IsChecked.GetValueOrDefault() then id|]
                if not (available() |> Array.exists (fun p -> Array.contains p.Id enabled)) then invalidOp "请至少选择一种可用的通信协议。"
                let requirePassword = verify.IsChecked.GetValueOrDefault()
                meter.Configure {
                    ClockEpoch=(if ticking.IsChecked.GetValueOrDefault() then 1L else 0L)
                    Iec={Methods=methods();Masters=masters();Rules=rules();Mappings=mappings();Address=Config.number "HDLC 服务端地址" 1 268435455 hdlc.Text;Port=Config.number "Wrapper 服务端口" 1 65535 port.Text}
                    Address=address.Text;LittleEndian=order.SelectedIndex=0;AllowFE=fe.IsChecked.GetValueOrDefault()
                    RequirePassword=requirePassword;Enabled=enabled
                    Password=if requirePassword then password.Text else meter.Options.Password }
                address.Text <- meter.Options.Address
                password.Text <- meter.Options.Password
                form.IsVisible <- false
                report "已应用电表设置"
                refresh()
            with e -> report e.Message
        form.Children.Add(locked)
        form.Children.Add(row [protocolLabel;protocols])
        form.Children.Add(row [label "HDLC 服务端地址";hdlc;label "Wrapper 服务端口";port;label "示例  LN · 主站 16 · 免密 · 网络端口另设"])
        form.Children.Add(row [label "表号";address;label "数值字节序";order;fe])
        form.Children.Add(row [ticking;label "日期及周次 YYMMDDWW · 时间 hhmmss · 停表期间继续走时"])
        form.Children.Add masterPanel
        form.Children.Add mappingPanel
        form.Children.Add accessPanel
        form.Children.Add methodPanel
        form.Children.Add(row [verify;password;label "前 2 位是权限，后 6 位是密码（十六进制）";action "应用设置" apply])
        refresh()
        let scroll = ScrollViewer(Content=form,MaxHeight=280.)
        row [toggle;summary],scroll,refresh

    let private editor (meter:Meter) report =
        let box = StackPanel(IsVisible=(meter.Rows.Length=0))
        let id = input "数据标识" 120. ""
        id.PlaceholderText <- "8 位十六进制"
        let name = input "标识名称" 196. ""
        name.PlaceholderText <- "名称（选填）"
        let preset = choice "选择常用标识" (Values.catalog |> Array.map (fun r -> r.Id+"  "+r.Name)) -1
        preset.Width <- 190.
        let fields = StackPanel()
        let help = label "报文中的字段按从上到下的顺序排列。"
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
            | None -> reset()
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
        let cancel = action "取消编辑" (fun () -> box.IsVisible <- false)
        let refreshEditor () =
            add.IsVisible <- not box.IsVisible
            if box.IsVisible then
                let key = (string id.Text).Trim().ToUpperInvariant()
                commit.Content <- if (meter.Find key).IsSome then "保存修改" else "添加到标识表"
        id.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then refreshEditor())
        reset()
        box.Children.Add(row [label "数据标识";id;preset;name])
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
        let panel = Grid(RowDefinitions=RowDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto"))
        let feedback = TextBlock(TextWrapping=TextWrapping.Wrap,FontSize=13.,VerticalAlignment=VerticalAlignment.Center)
        let report msg = feedback.Text <- msg
        let summary,form,refreshSettings = settings meter available report
        let edit,show,add,refreshEditor = editor meter report
        let graph,refreshGraph = chart meter
        let table = StackPanel(Spacing=3.)
        let listing = TextBlock(TextWrapping=TextWrapping.Wrap,IsVisible=false)
        let listObjects = action "OBIS 目录" (fun () -> listing.IsVisible <- not listing.IsVisible)
        let scroll = ScrollViewer(Content=stack [listing;table],MinHeight=100.,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto)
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
                    let impact = if missing.Length=0 then "" else "将失效的 OBIS："+String.concat "、" missing+"。"
                    ask $"{impact}导入这 {count} 个标识会替换现有的全部标识和值，并清空曲线历史。继续导入吗？" "替换并导入" (fun () ->
                        meter.Import json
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
            listing.Text <- Cosem.describe meter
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
                        let modify = action "编辑" (fun () -> meter.Find id |> Option.iter show)
                        let watch = action "曲线" (fun () ->
                            let index = r.Types |> Array.tryFindIndex (fun t -> not (t.StartsWith("Hex",StringComparison.Ordinal))) |> Option.defaultValue 0
                            meter.Watch(id,index)
                            refreshGraph())
                        AutomationProperties.SetName(watch,"查看曲线 "+id)
                        let remove = action "删除" (fun () -> ask $"删除标识 {id} 和它的当前值？" "确认删除" (fun () ->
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

        panel.RowDefinitions[5].MinHeight <- 102.
        for c in [summary :> Control;form;row [add;load;export;listObjects;count;feedback];edit;confirm;scroll;graph] do
            Grid.SetRow(c,panel.Children.Count)
            panel.Children.Add c
        let refresh () =
            refreshEditor()
            refreshSettings()
            if revision<>meter.Revision then render()
            if meter.Error<>"" then report meter.Error
            refreshGraph()
        let timer = DispatcherTimer(Interval=TimeSpan.FromMilliseconds 250.)
        timer.Tick.Add(fun _ -> refresh())
        panel.AttachedToVisualTree.Add(fun _ -> refresh();timer.Start())
        panel.DetachedFromVisualTree.Add(fun _ -> timer.Stop())
        refresh()
        panel :> Control
