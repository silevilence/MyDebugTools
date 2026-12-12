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

open Ui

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
    let show (d:Device) =
        let input key label = field label (d.Get key) (fun v ->
            if v <> d.Get key then attempt (fun () -> d.Set(key,v)))
        let fields = stack [
            row [input "Name" "设备名称"; input "UdpAddress" "UDP 本地地址"; input "UdpPort" "本地端口"]
            row [input "Target" "默认目标 IP（可选）"; input "TargetPort" "目标端口（可选）"]
            TextBlock(Text="模拟协议   ·   仅接收") ]
        let state = TextBlock(VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap)
        let toggle = button "开启" (fun () ->
            if d.Running then d.Close() |> ignore
            else attempt d.Open)
        let log = TextBox(IsReadOnly=true,AcceptsReturn=true,FontFamily=FontFamily("Consolas"))
        AutomationProperties.SetName(log,"设备日志")
        let mutable last = -1L
        refresh <- fun () ->
            state.Text <- $"{d.Name}   ·   {d.State}   ·   收 {d.Received} 包"
            fields.IsEnabled <- not d.Running
            toggle.Content <- if d.Running then "关闭" else "开启"
            toggle.IsEnabled <- d.State <> "关闭中"
            if last <> d.Received then
                last <- d.Received
                log.Text <- d.Logs |> Array.map (fun e ->
                    let time = e.Time.ToString("HH:mm:ss.fff")
                    $"{time}   {e.Kind}   {e.Peer}   {e.Bytes.Length} B   {Convert.ToHexString e.Bytes}") |> String.concat Environment.NewLine
        refresh()
        details.Content <- dock (stack [row [toggle; state];fields;title "设备日志"]) log

    let create = button "新建设备" (fun () -> attempt (fun () -> show (fleet.Add "设备 1")))
    let root = dock (stack [row [title "模拟设备"; create];status]) details
    do
        root.Margin <- Thickness(12.)
        if fleet.Devices.Length > 0 then show fleet.Devices[0]
        else details.Content <- TextBlock(Text="新建设备，选择通信方式后开启接收。")
        timer.Tick.Add(fun _ -> refresh())
        root.AttachedToVisualTree.Add(fun _ -> timer.Start())
        root.DetachedFromVisualTree.Add(fun _ -> timer.Stop())
    member _.Root = root

type Plugin() =
    interface IDesktopPlugin with
        member _.Activate reg =
            let path = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"),"MyDebugTools","devices.json")
            let fleet = new Fleet(path)
            reg.Own fleet
            PageDocumentation.describe reg "devices" "配置并运行模拟设备，查看通信日志"
            let page = lazy (DevicePage(fleet).Root)
            reg.Page {Id="devices";Title="模拟设备";Create=fun () -> page.Value}
