namespace MyDebugTools.Devices

open System
open System.IO
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Avalonia.Platform.Storage
open MyDebugTools.Contracts

module Ui =
    let title text =
        TextBlock.create [TextBlock.text text; TextBlock.fontSize 18.; TextBlock.fontWeight FontWeight.SemiBold]
        |> VirtualDom.create
    let button text action =
        let b = Button(Content=text)
        b.Click.Add(fun _ -> action())
        b
    let stack (xs: Control list) =
        let panel = StackPanel(Spacing=8.)
        for x in xs do panel.Children.Add x
        panel
    let row (xs: Control list) =
        let panel = WrapPanel()
        for x in xs do
            x.Margin <- Thickness(0.,0.,10.,6.)
            panel.Children.Add x
        panel
    let field label value changed =
        let edit = TextBox(Text=value, Width=148.)
        AutomationProperties.SetName(edit,label)
        edit.TextChanged.Add(fun _ -> changed (string edit.Text))
        stack [TextBlock(Text=label); edit]
    let dock (top: Control) (content: Control) =
        let panel = DockPanel()
        DockPanel.SetDock(top,Dock.Top)
        panel.Children.Add top
        panel.Children.Add content
        panel

    let saveFile (owner: Control) name content report = task {
        try
            let! file = (TopLevel.GetTopLevel owner).StorageProvider.SaveFilePickerAsync(FilePickerSaveOptions(SuggestedFileName=name))
            if not (isNull file) then
                use! stream = file.OpenWriteAsync()
                stream.SetLength 0L
                use writer = new StreamWriter(stream)
                writer.Write(content():string)
                writer.Flush()
                report ("已导出 " + file.Name)
        with e -> report e.Message
    }

open Ui

type LogView(d:Device,report) =
    let rows = Collections.ObjectModel.ObservableCollection<string>()
    let view = ListBox(ItemsSource=rows,FontFamily=FontFamily("Consolas"))
    let count = TextBlock(VerticalAlignment=VerticalAlignment.Center)
    let mutable last = -1L
    let mutable text = false
    let mutable follow = true
    let display = Button(Content="切换文本")
    let pause = Button(Content="暂停跟随")
    let export = button "导出日志" (fun () -> saveFile view "device-log.txt" d.ExportLog report |> ignore)
    let clear = button "清空日志" d.ClearLog
    let panel =
        let commands = row [display;pause;export;clear]
        for item in commands.Children do
            let b = item :?> Button
            b.FontSize <- 12.
            b.Padding <- Thickness(6.,3.)
            b.MinHeight <- 24.
            b.Margin <- Thickness(0.,0.,5.,3.)
        dock (row [title "设备日志";count;commands]) view
    let update () =
        let revision,dropped = d.LogVersion
        if last <> revision then
            let entries = d.Logs
            let added = min entries.Length (int (min 2000L (revision-last)))
            if last < 0L || entries.Length=0 then rows.Clear()
            while rows.Count > entries.Length-added do rows.RemoveAt 0
            for i = rows.Count to entries.Length-1 do rows.Add(entries[i].Format text)
            last <- revision
            count.Text <- $"{rows.Count}/2000 条 · 已淘汰 {dropped}"
            if follow && rows.Count>0 then view.ScrollIntoView(rows.Count-1)
    do
        AutomationProperties.SetName(view,"设备日志")
        ScrollViewer.SetHorizontalScrollBarVisibility(view,Primitives.ScrollBarVisibility.Auto)
        display.Click.Add(fun _ ->
            text <- not text
            display.Content <- if text then "切换 HEX" else "切换文本"
            last <- -1L
            update())
        pause.Click.Add(fun _ ->
            follow <- not follow
            pause.Content <- if follow then "暂停跟随" else "恢复跟随"
            if follow && rows.Count>0 then view.ScrollIntoView(rows.Count-1))
    member _.Panel = panel
    member _.Update() = update()


type DevicePage(fleet: Fleet) =
    let status = TextBlock(TextWrapping=TextWrapping.Wrap)
    let details = ContentControl(HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch)
    let timer = DispatcherTimer(Interval=TimeSpan.FromMilliseconds 150.)
    let mutable refresh = ignore
    let attempt action =
        try
            status.Text <- ""
            action()
        with e -> status.Text <- e.Message
    let logViews = Collections.Generic.Dictionary<Device,LogView>()
    let list = StackPanel(Spacing=6.)
    let body = Grid(ColumnDefinitions=ColumnDefinitions("250,6,*"))
    let split = Grid(RowDefinitions=RowDefinitions("*,6,158"))
    let editor = ContentControl(HorizontalContentAlignment=HorizontalAlignment.Stretch)
    let mutable current: Device option = None
    let mutable updateProtocols = ignore
    let mutable updateRows = ignore
    let notice = StackPanel(Spacing=6.)
    let toggle (d:Device) =
        button "开启" (fun () ->
            if d.Running then
                task {
                    try do! d.Close()
                    with e -> status.Text <- e.Message
                } |> ignore
            else attempt d.Open)
    let saveLayout () =
        attempt (fun () ->
            let size = [|body.ColumnDefinitions[0].ActualWidth; split.RowDefinitions[2].ActualHeight|]
            File.WriteAllText(fleet.LayoutFile, System.Text.Json.JsonSerializer.Serialize size))
    let rec select device =
        current <- device
        notice.Children.Clear()
        status.Text <- ""
        editor.Content <- null
        details.Content <- null
        split.IsVisible <- device.IsSome
        refresh <- ignore
        updateProtocols <- ignore
        device |> Option.iter show
        list.Children.Clear()
        let updates = [
            for d in fleet.Devices do
                let summary = TextBlock(TextWrapping=TextWrapping.Wrap)
                let pick = button "" (fun () -> select (Some d))
                pick.HorizontalAlignment <- HorizontalAlignment.Stretch
                pick.Content <- summary
                let power = toggle d
                power.HorizontalAlignment <- HorizontalAlignment.Right
                let line = Grid(ColumnDefinitions=ColumnDefinitions("*,Auto"),ColumnSpacing=4.)
                Grid.SetColumn(power,1)
                line.Children.Add pick
                line.Children.Add power
                list.Children.Add line
                let marker = if current = Some d then "▸ " else ""
                yield fun () ->
                    summary.Text <- $"{marker}{d.Name}\n{d.Summary}\n{d.State} · 收 {d.Received} · 发 {d.Sent} 次"
                    power.Content <- if d.Running then "关闭" else "开启"
                    power.IsEnabled <- d.State <> "关闭中" ]
        updateRows <- fun () -> for update in updates do update()
        updateRows()
    and show (d:Device) =
        let input key label = field label (d.Get key) (fun v ->
            if v <> d.Get key then attempt (fun () -> d.Set(key,v)))
        let choose key label options =
            let values = Seq.toArray options
            let box = ComboBox(ItemsSource=values,MinWidth=120.)
            box.SelectedIndex <- values |> Array.tryFindIndex ((=) (d.Get key)) |> Option.defaultValue -1
            box.PlaceholderText <- d.Get key
            AutomationProperties.SetName(box,label)
            box.SelectionChanged.Add(fun _ ->
                if box.SelectedIndex>=0 && d.Get key <> values[box.SelectedIndex] then
                    attempt (fun () ->
                        d.Set(key,values[box.SelectedIndex])
                        if key="Mode" || key="Flow" || key="Retry" then select current))
            stack [TextBlock(Text=label);box]
        let advanced caption (items: Control list) =
            Expander(Header=caption,Content=row items,IsExpanded=(body.Bounds.Width>=960.))
        let fieldError = TextBlock(TextWrapping=TextWrapping.Wrap)
        let validate () =
            try
                Config.validate d.Get
                fieldError.Text <- ""
            with e -> fieldError.Text <- e.Message
            fieldError.IsVisible <- not (String.IsNullOrEmpty fieldError.Text)
        let connection =
            match d.Get "Mode" with
            | "TCP Server" ->
                row [input "ListenIP" "监听 IP"; input "ListenPort" "监听端口"; input "Limit" "最大连接数"] :> Control
            | "TCP Client" ->
                stack [
                    row [input "Host" "远端主机"; input "RemotePort" "远端端口"
                         input "Timeout" "连接超时 (ms)"; choose "Retry" "自动重连" ["关";"开"]
                         if d.Get "Retry"="开" then input "Interval" "重试间隔 (ms)"]
                    advanced "本地绑定" [input "LocalIP" "本地 IP（可选）"; input "LocalPort" "本地端口（可选）"]
                ] :> Control
            | "串口" ->
                row [
                    choose "Port" "串口" (Ports.SerialPort.GetPortNames())
                    button "刷新串口" (fun () -> select current)
                    input "Baud" "波特率"; choose "Bits" "数据位" ["5";"6";"7";"8"]
                    choose "Parity" "校验位" (Enum.GetNames<Ports.Parity>())
                    choose "Stop" "停止位" ["One";"OnePointFive";"Two"]
                    input "Gap" "分帧空闲间隔 (ms)"
                    advanced "流控与控制信号" [
                        choose "Flow" "流控" (Enum.GetNames<Ports.Handshake>())
                        choose "DTR" "DTR" ["开";"关"]
                        if not ((d.Get "Flow").Contains "RequestToSend") then choose "RTS" "RTS" ["开";"关"] ]
                ] :> Control
            | _ ->
                stack [
                    row [input "UdpAddress" "UDP 本地地址";input "UdpPort" "本地端口"]
                    advanced "主动发送目标（可选）" [input "Target" "默认目标 IP";input "TargetPort" "目标端口"]
                ] :> Control
        let choices () = Array.append [|"","仅接收"|] (fleet.Protocols |> Array.map (fun p -> p.Id,p.Title))
        let mutable protocols = choices()
        let mutable updating = false
        let picker = ComboBox(ItemsSource=Array.map snd protocols, MinWidth=160.)
        AutomationProperties.SetName(picker,"模拟协议")
        picker.SelectedIndex <- protocols |> Array.tryFindIndex (fun (id,_) -> id=d.Get "Protocol") |> Option.defaultValue -1
        picker.PlaceholderText <- "协议不可用"
        let protocolPanel = ContentControl()
        let displayPanel () =
            try
                protocolPanel.Content <-
                    match d.Panel() with
                    | Some panel -> panel
                    | None ->
                        let hint =
                            match d.Get "Protocol" with
                            | "" -> "只接收并记录数据"
                            | "devices.echo" -> "按原始字节回复本次发送方"
                            | _ -> "此协议没有专属面板"
                        TextBlock(Text=hint,Opacity=0.75) :> Control
            with e -> protocolPanel.Content <- TextBlock(Text=e.Message,TextWrapping=TextWrapping.Wrap)
        displayPanel()
        updateProtocols <- fun () ->
            let wasPresent = picker.SelectedIndex>=0
            updating <- true
            protocols <- choices()
            picker.ItemsSource <- Array.map snd protocols
            picker.SelectedIndex <- protocols |> Array.tryFindIndex (fun (id,_) -> id=d.Get "Protocol") |> Option.defaultValue -1
            updating <- false
            if wasPresent <> (picker.SelectedIndex>=0) then
                protocolPanel.Content <- null
                d.RefreshProtocol()
                displayPanel()
        picker.SelectionChanged.Add(fun _ ->
            if not updating && picker.SelectedIndex>=0 then attempt (fun () -> d.Set("Protocol",fst protocols[picker.SelectedIndex]); displayPanel()))
        let fields = stack [
            row [input "Name" "设备名称";choose "Mode" "通信方式" ["UDP";"串口";"TCP Client";"TCP Server"]]
            connection
            fieldError
            row [TextBlock(Text="模拟协议",VerticalAlignment=VerticalAlignment.Center);picker] ]
        let state = TextBlock(VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap)
        let connections = TextBlock(TextWrapping=TextWrapping.Wrap)
        let copy = button "复制" (fun () -> attempt (fun () -> select (Some(fleet.Copy d))))
        let remove = button "删除" (fun () ->
            notice.Children.Clear()
            let cancel () = notice.Children.Clear()
            let delete () = task {
                try
                    do! fleet.Delete d
                    logViews.Remove(d) |> ignore
                    select (fleet.Devices |> Array.tryHead)
                with e -> status.Text <- e.Message
            }
            notice.Children.Add(row [
                TextBlock(Text= $"将关闭并删除 {d.Name} 的设置和日志")
                button "确认删除" (fun () -> delete() |> ignore); button "取消" cancel ]))
        if not (logViews.ContainsKey d) then logViews[d] <- LogView(d,fun msg -> status.Text <- msg)
        let log = logViews[d]
        refresh <- fun () ->
            state.Text <- $"{d.Name}   ·   {d.State}   ·   收 {d.Received} · 发 {d.Sent} 次"
            connections.IsVisible <- d.Get "Mode"="TCP Server" && d.Running
            if connections.IsVisible then
                let peers = d.Peers
                connections.Text <- $"当前连接 {peers.Length}   " + (peers |> Array.map _.Address |> String.concat "   ·   ")
            if not d.Running then validate()
            fields.IsEnabled <- not d.Running
            log.Update()
        refresh()
        let header = row [state;copy;remove]
        let content = ScrollViewer(Content=stack [connections;fields;protocolPanel])
        editor.Content <- dock header content
        details.Content <- log.Panel

    let create = button "新建设备" (fun () -> attempt (fun () ->
        select (Some(fleet.Add $"设备 {fleet.Devices.Length+1}"))))
    let chooseMany caption options confirm =
        notice.Children.Clear()
        let boxes = options |> Array.map (fun (text,valid) ->
            CheckBox(Content=text,IsChecked=Nullable valid,IsEnabled=valid))
        let all selected =
            for box in boxes do box.IsChecked <- Nullable(selected && box.IsEnabled)
        let run () =
            let chosen = [|for i,box in Array.indexed boxes do if box.IsChecked.GetValueOrDefault() then yield i|]
            if chosen.Length=0 then status.Text <- "请至少勾选一台有效设备"
            else attempt (fun () -> confirm chosen; notice.Children.Clear())
        notice.Children.Add(ScrollViewer(MaxHeight=190.,Content=stack [for box in boxes -> box :> Control]))
        notice.Children.Add(row [
            button "全选" (fun () -> all true); button "全不选" (fun () -> all false)
            button caption run; button "取消" (fun () -> notice.Children.Clear()) ])
    let export = button "导出设置" (fun () ->
        let devices = fleet.Devices
        if devices.Length=0 then status.Text <- "请先新建设备"
        else
            chooseMany "导出所选" (devices |> Array.map (fun d -> d.Name+" · "+d.Summary,true)) (fun indices ->
                let json = fleet.Export(indices |> Array.map (fun i -> devices[i]))
                saveFile body "devices.json" (fun () -> json) (fun msg -> status.Text <- msg) |> ignore))
    let importFile () = task {
        try
            let! files = (TopLevel.GetTopLevel body).StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title="导入模拟设备设置"))
            if files.Count>0 then
                use! stream = files[0].OpenReadAsync()
                use reader = new StreamReader(stream)
                let! json = reader.ReadToEndAsync()
                let preview = fleet.Preview json
                chooseMany "新增所选设备" (preview |> Array.map (fun item -> item.Description,item.Valid)) (fun indices ->
                    fleet.Import(indices |> Array.map (fun i -> preview[i]))
                    select (fleet.Devices |> Array.tryLast)
                    status.Text <- $"已新增 {indices.Length} 台设备，均已关闭")
        with e -> status.Text <- "导入失败 · "+e.Message
    }
    let import = button "导入设置" (fun () -> importFile() |> ignore)
    let root = dock (stack [row [title "模拟设备"; create;import;export];notice;status]) body
    do
        let vertical = GridSplitter(Width=6., ResizeDirection=GridResizeDirection.Columns)
        let horizontal = GridSplitter(Height=6., ResizeDirection=GridResizeDirection.Rows)
        vertical.DragCompleted.Add(fun _ -> saveLayout())
        horizontal.DragCompleted.Add(fun _ -> saveLayout())
        if File.Exists fleet.LayoutFile then
            attempt (fun () ->
                let sizes = System.Text.Json.JsonSerializer.Deserialize<float[]>(File.ReadAllText fleet.LayoutFile)
                body.ColumnDefinitions[0].Width <- GridLength sizes[0]
                split.RowDefinitions[2].Height <- GridLength sizes[1])
        body.ColumnDefinitions[0].MinWidth <- 130.
        split.RowDefinitions[2].MinHeight <- 90.
        body.SizeChanged.Add(fun e -> body.ColumnDefinitions[0].MaxWidth <- max 130. (e.NewSize.Width*0.45))
        split.SizeChanged.Add(fun e -> split.RowDefinitions[2].MaxHeight <- max 90. (e.NewSize.Height*0.5))
        Grid.SetColumn(vertical,1)
        Grid.SetColumn(split,2)
        Grid.SetRow(horizontal,1)
        Grid.SetRow(details,2)
        split.Children.Add editor
        split.Children.Add horizontal
        split.Children.Add details
        body.Children.Add(ScrollViewer(Content=list))
        body.Children.Add vertical
        body.Children.Add split
        status.IsVisible <- false
        status.PropertyChanged.Add(fun e ->
            if e.Property=TextBlock.TextProperty then status.IsVisible <- not (String.IsNullOrWhiteSpace status.Text))
        root.Margin <- Thickness(8.)
        select (fleet.Devices |> Array.tryHead)
        timer.Tick.Add(fun _ -> updateRows(); refresh())
        root.AttachedToVisualTree.Add(fun _ -> timer.Start())
        root.DetachedFromVisualTree.Add(fun _ -> timer.Stop())
    member _.Reload() = updateProtocols()
    member _.Root = root

module DeviceWorkspace =
    let register (reg:Registration) path =
        let registry = reg :?> IProtocolRegistry
        let fleet = new Fleet(path,(fun () -> registry.Available("devices","protocol")),registry.Owner)
        reg.Own fleet
        PageDocumentation.describe reg "devices" "配置并运行模拟设备，查看通信日志"
        let page = lazy (DevicePage(fleet))
        let affected protocol =
            fleet.Devices |> Array.filter (fun d ->
                d.Running && (protocol |> Option.forall (fun id -> d.Get "Protocol"=id)))
        registry.Publish {
            PageId="devices";PointId="protocol";Version=1
            Changed=fun () ->
                if page.IsValueCreated then page.Value.Reload()
                for device in fleet.Devices do device.RefreshProtocol()
            Affected=fun protocol -> affected protocol |> Array.map (fun d -> d.Name+" · "+d.Summary)
            StopDevices=fun protocol -> task {
                for d in affected protocol do do! d.Close()
            }
        }
        registry.Register Echo.definition
        reg.Page {Id="devices";Title="模拟设备";Create=fun () -> page.Value.Root}
        fleet

type Plugin() =
    interface IDesktopPlugin with
        member _.Activate reg =
            let path = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"),"MyDebugTools","devices.json")
            DeviceWorkspace.register reg path |> ignore
