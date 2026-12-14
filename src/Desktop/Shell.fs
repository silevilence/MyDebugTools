module MyDebugTools.Desktop.Shell

open System
open System.Collections.Generic
open System.IO
open Avalonia
open Avalonia.Automation
open Avalonia.Automation.Peers
open Avalonia.Automation.Provider
open Avalonia.Controls
open Avalonia.Interactivity
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open Avalonia.Layout
open Avalonia.Input.Platform
open Avalonia.Platform.Storage
open MyDebugTools.Contracts
open MyDebugTools.Host
open MyDebugTools.Samples

// Avalonia's stock menu peer exposes toggles only. Expose our navigation and
// submenu operations to keyboard-independent Windows automation clients.
type private SubmenuPeer(item: MenuItem) =
    inherit MenuItemAutomationPeer(item)
    interface IExpandCollapseProvider with
        member _.Expand() = item.Open()
        member _.Collapse() = item.Close()
        member _.ShowsMenu = true
        member _.ExpandCollapseState =
            if item.IsSubMenuOpen then ExpandCollapseState.Expanded else ExpandCollapseState.Collapsed

type private ActionPeer(item: MenuItem) =
    inherit MenuItemAutomationPeer(item)
    interface IInvokeProvider with
        member _.Invoke() =
            if item.IsEnabled then
                item.RaiseEvent(RoutedEventArgs(MenuItem.ClickEvent))
                match item.Parent with
                | :? MenuItem as parent -> parent.Close()
                | _ -> ()

type private ShellMenuItem(title: string) =
    inherit MenuItem(Header = title)
    override _.StyleKeyOverride = typeof<MenuItem>
    override item.OnCreateAutomationPeer() =
        if item.HasSubMenu then SubmenuPeer(item) else ActionPeer(item)

let private button (label: string) (run: unit -> unit) =
    Button.create [ Button.content label; Button.onClick (fun _ -> run()) ]

let private targets (window: Window) (host: Host) openTask =
    let active = TextBlock(Text = "当前目标 · 尚未选择", TextWrapping = Media.TextWrapping.Wrap)
    let feedback = TextBlock(TextWrapping = Media.TextWrapping.Wrap)
    let diagnostics = DiagnosticPanel()
    let pid = TextBox(PlaceholderText = "进程 ID")
    AutomationProperties.SetName(pid, "进程 ID")
    let file = TextBox(PlaceholderText = "DLL 文件路径")
    AutomationProperties.SetName(file, "目标 DLL 路径")
    let next = Button(IsVisible = false)
    let show action subject source =
        try
            let target, runtime = Targets.inspect (source())
            let name =
                match target.Source with
                | DllFile path -> Path.GetFileName path
                | ProcessId id ->
                    use proc = Diagnostics.Process.GetProcessById id
                    $"{proc.ProcessName} · PID {id}"
            host.Target <- Some target
            active.Text <- $"当前目标 · {name} · 目标 {target.Architecture} · 宿主 {Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}"
            feedback.Text <- if runtime then "所需运行时已安装。" else $"执行需要 .NET 10 {target.Architecture} 运行时。可以继续静态浏览。"
            diagnostics.Clear()
            next.Content <- match target.Source with DllFile _ -> "在 DLL 工作台打开" | ProcessId _ -> "进入监控准备"
            next.IsVisible <- true
        with e ->
            feedback.Text <-
                match e with
                | :? IO.FileNotFoundException | :? IO.DirectoryNotFoundException -> "文件不存在。请检查路径或重新选择 DLL。"
                | :? ComponentModel.Win32Exception as err when err.NativeErrorCode = 87 -> "进程已退出或不存在。请重新选择进程。"
                | :? BadImageFormatException -> "文件不是可识别的 DLL。请重新选择。"
                | _ -> e.Message
            diagnostics.Show("调试目标", action, subject, feedback.Text + Environment.NewLine + e.Message)
            if action = "选择进程" then pid.Focus() |> ignore
    let openFile path =
        show "选择文件" (string path) (fun () ->
            if String.IsNullOrWhiteSpace path then invalidOp "请填写 DLL 文件路径。"
            DllFile(Path.GetFullPath path))
    next.Click.Add(fun _ ->
        match host.Target |> Option.map _.Source with
        | Some (DllFile path) -> openTask ["dll.debugger"] "dll.debugger" "导出" (Some path)
        | Some (ProcessId _) -> openTask ["api.monitor"] "api.monitor" "" None
        | None -> ())
    let panel = StackPanel(Spacing = 8.)
    let fileSection = StackPanel(Spacing = 8.)
    fileSection.Children.Add(WorkspaceUi.section "DLL 文件路径")
    let browse = button "浏览 DLL…" (fun () ->
        task {
            let! files = window.StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title = "选择目标 DLL"))
            if files.Count > 0 then
                file.Text <- files[0].TryGetLocalPath()
                openFile file.Text
        } |> ignore) |> VirtualDom.create
    fileSection.Children.Add(WorkspaceUi.commandLine file browse)
    fileSection.Children.Add(button "选择目标 DLL" (fun () -> openFile file.Text) |> VirtualDom.create)
    file.KeyDown.Add(fun e ->
        if e.Key = Input.Key.Enter then openFile file.Text; e.Handled <- true)
    panel.Children.Add(WorkspaceUi.surface fileSection)
    let selectProcess () =
        show "选择进程" ("PID " + string pid.Text) (fun () ->
            if String.IsNullOrWhiteSpace pid.Text then invalidOp "请输入大于 0 的进程 ID。"
            match Int32.TryParse pid.Text with
            | true, id when id > 0 -> ProcessId id
            | _ -> invalidOp "进程 ID 须为大于 0 的整数。请修改后重试。")
    let processSection = StackPanel(Spacing = 8.)
    processSection.Children.Add(WorkspaceUi.section "进程 ID")
    processSection.Children.Add(WorkspaceUi.commandLine pid (button "选择目标进程" selectProcess |> VirtualDom.create))
    panel.Children.Add(WorkspaceUi.surface processSection)
    panel.Children.Add active
    panel.Children.Add next
    pid.KeyDown.Add(fun e ->
        if e.Key = Input.Key.Enter then selectProcess(); e.Handled <- true)
    panel.Children.Add feedback
    panel.Children.Add diagnostics.Control
    panel

type MainWindow() as window =
    inherit Window(Title = "MyDebugTools", Width = 860., Height = 580., MinWidth = 580., MinHeight = 400.)
    let host = new Host()
    let catalog = LocalPlugins(host, Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "MyDebugTools", "plugins.json"))
    let inspection = Inspection(host, catalog, fun read -> Avalonia.Threading.Dispatcher.UIThread.Invoke(Func<string>(read)))
    let folderInput = TextBox(PlaceholderText = "输入编译目录，或留空选择 plugin.json 并启用")
    let cache = Dictionary<string, Control>()
    let menu = Menu()
    let actionsMenu = Menu()
    let navigationHandlers = ResizeArray<IDisposable>()
    let actionHandlers = ResizeArray<IDisposable>()
    let clearMenu (menu: Menu) (handlers: ResizeArray<IDisposable>) =
        for handler in handlers do handler.Dispose()
        handlers.Clear()
        menu.Items.Clear()
    let actionResult = TextBlock(Margin = Thickness(24., 0., 24., 8.))
    let protocols = MyDebugTools.Devices.Builtins.protocols
    let workspace = Workspace(window, protocols |> Array.map _.Id)
    let pageArea = workspace.Control
    let views = ShellMenuItem("视图")
    let layoutMenu = ShellMenuItem("布局")
    let toolMenu = ShellMenuItem("工具")
    let manager = StackPanel(Spacing = 8.)
    let feedback = TextBlock(TextWrapping = Media.TextWrapping.Wrap)
    let managerDiagnostic = DiagnosticPanel()
    let filter = TextBox(PlaceholderText = "按插件名称查找")
    let flat = CheckBox(Content = "全部插件（平表）")
    let notices = Dictionary<string, string>()
    let rows = StackPanel(Spacing = 8.)
    let expandedPlugins = HashSet<string>()
    let mutable closeAfterChange = false
    let mutable current = "core.home"
    let dllRequests = Event<string * string option>()
    let home = StackPanel(Spacing = 12.)
    let targetPicker = Expander(Header = "选择 DLL 或进程", HorizontalAlignment = HorizontalAlignment.Stretch)
    let mutable homeFirstAction: Button option = None
    let homeMessage = TextBlock(TextWrapping = Media.TextWrapping.Wrap)
    let mutable opening = false
    let updates = Updates.Panel(window, host, fun () -> manager.IsEnabled && not opening)

    let versionBar =
        let version = TextBlock(Text = $"MyDebugTools {Updates.current} · Windows x64", VerticalAlignment = VerticalAlignment.Center)
        WorkspaceUi.commandLine version updates.Check

    let confirmStop target verb = task {
        let dialog = Window(Title = verb + "插件", Width = 460., Height = 180.,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner)
        dialog.Content <- StackPanel.create [
            StackPanel.margin 16.
            StackPanel.spacing 8.
            StackPanel.children [
                TextBlock.create [ TextBlock.text $"正在采集：{target}" ]
                button "继续监控" (fun () -> dialog.Close(false))
                button ("结束采集并" + verb) (fun () -> dialog.Close(true))
            ]
        ] |> VirtualDom.create
        return! dialog.ShowDialog<bool>(window)
    }

    let confirmMonitor id verb = task {
        match host.Monitor id with
        | Some session ->
            match session.Target() with
            | Some target ->
                let! stop = confirmStop target verb
                if stop then do! session.Stop()
                return stop
            | None -> return true
        | None -> return true
    }

    let continueChange id verb = task {
        let devices = host.AffectedDevices id
        let! approved = task {
            if devices.Length=0 then return true
            else
                let dialog = Window(Title="关闭模拟设备并"+verb, Width=480., SizeToContent=SizeToContent.Height,
                                    WindowStartupLocation=WindowStartupLocation.CenterOwner)
                let panel = StackPanel(Margin=Thickness 18.,Spacing=12.)
                panel.Children.Add(TextBlock(Text="以下模拟设备将断开通信，设置和日志保留。"))
                let names = TextBlock(Text=String.concat Environment.NewLine devices,TextWrapping=Media.TextWrapping.Wrap)
                panel.Children.Add(ScrollViewer(Content=names,MaxHeight=260.))
                for caption,result in ["取消，继续运行",false; "关闭设备并"+verb,true] do
                    let button = Button(Content=caption)
                    button.Click.Add(fun _ -> dialog.Close result)
                    panel.Children.Add button
                dialog.Content <- panel
                return! dialog.ShowDialog<bool>(window)
        }
        if not approved then return false
        else
            let! proceed = confirmMonitor id verb
            if proceed then do! host.StopDevices id
            return proceed
    }

    let confirmTemporary id directory =
        let dialog = Window(Title = "确认加载临时插件", Width = 480., SizeToContent = SizeToContent.Height,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner)
        let body = StackPanel(Spacing = 8., Margin = Thickness 16.)
        body.Children.Add(TextBlock(Text = $"加载本次编译快照？\n插件 ID · {id}\n来源目录 · {directory}", TextWrapping = Media.TextWrapping.Wrap))
        body.Children.Add(button "取消" (fun () -> dialog.Close(false)) |> VirtualDom.create)
        body.Children.Add(button "确认加载此快照" (fun () -> dialog.Close(true)) |> VirtualDom.create)
        dialog.Content <- body
        dialog.ShowDialog<bool>(window)

    let changeOnDesktop work =
        let run () = task {
            if not manager.IsEnabled || opening then invalidOp "桌面正在更改插件，请稍后重试"
            workspace.Save(catalog.FormalEnabled, current)
            manager.IsEnabled <- false
            menu.IsEnabled <- false
            home.IsEnabled <- false
            try return! work()
            finally
                manager.IsEnabled <- true
                menu.IsEnabled <- true
                home.IsEnabled <- true
                if closeAfterChange then window.Close()
        }
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync<string>(Func<Threading.Tasks.Task<string>>(run))

    let temporary = TemporaryCommands(catalog, changeOnDesktop, confirmTemporary,
                                      (fun id -> continueChange id "切换"), fun () -> window.RefreshPlugins())
    let developer = new DeveloperServer(Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "MyDebugTools", "developer.json"),
                                        Updates.current, inspection.Tools @ temporary.Tools)

    let updateNavigation id =
        current <- id
        clearMenu actionsMenu actionHandlers
        actionResult.Text <- ""
        let actions = host.Actions id
        actionsMenu.IsVisible <- not actions.IsEmpty
        if not actions.IsEmpty then
            let group = ShellMenuItem("页面操作")
            for title, invoke in actions do
                let item = ShellMenuItem(title)
                actionHandlers.Add(item.Click.Subscribe(fun _ ->
                    try actionResult.Text <- invoke()
                    with e -> actionResult.Text <- e.Message))
                group.Items.Add item |> ignore
            actionsMenu.Items.Add group |> ignore
        for item in Seq.append (menu.Items |> Seq.cast<MenuItem>) (toolMenu.Items |> Seq.cast<MenuItem>) do
            item.FontWeight <- if unbox<string> item.Tag = id then Media.FontWeight.Bold else Media.FontWeight.Normal

    let rec navigate id =
        updateNavigation id
        let page = host.Pages |> List.find (fun p -> p.Id = id)
        match cache.TryGetValue id with
        | true, control -> workspace.Show(id, page.Title, control)
        | _ ->
            let control = page.Create()
            cache.Add(id, control)
            workspace.Show(id, page.Title, control)

    and openTask plugins destination tab file =
        if not opening then
            opening <- true
            home.IsEnabled <- false
            task {
                try
                    try
                        for id in plugins do
                            if not (host.Enabled id) then do! catalog.EnableAsync(id, ignore)
                        current <- destination
                        refresh()
                        if destination = "dll.debugger" then dllRequests.Trigger(tab, file)
                        pageArea.Focus() |> ignore
                    with e -> homeMessage.Text <- $"打开失败。请到插件管理检查所需插件。{e.GetBaseException().Message}"
                finally
                    opening <- false
                    home.IsEnabled <- true
            } |> ignore

    and change id reload =
        task {
            manager.IsEnabled <- false
            menu.IsEnabled <- false
            try
                try
                    let enabled = host.Enabled id
                    let! proceed = continueChange id (if reload then "重新加载" else "停用")
                    if proceed then
                        let detach () =
                            if enabled then
                                host.Disable id
                                refresh() // Drop all old page instances before reopening the same IDs.
                        if reload || not enabled then do! catalog.EnableAsync(id, detach)
                        else detach()
                        feedback.Text <- ""
                        notices[id] <- if reload then "已重新加载" elif enabled then "已停用" else "已启用"
                with e ->
                    feedback.Text <- e.GetBaseException().Message
                    notices[id] <- feedback.Text
                    managerDiagnostic.Show("插件管理", (if reload then "重新加载" else "更改启用状态"), id, feedback.Text)
            finally
                refresh()
                manager.IsEnabled <- true
                menu.IsEnabled <- true
                if closeAfterChange then window.Close()
        } |> ignore

    and addDirectory path enable =
        try
            catalog.AddDirectory path
            let plugin = host.Plugins |> List.find (fun p -> catalog.Directory p.Id = Some(Path.GetFullPath path))
            filter.Text <- plugin.Title
            managerDiagnostic.Clear()
            folderInput.Text <- ""
            feedback.Text <- ""
            if enable then change plugin.Id false else refresh()
        with e ->
            feedback.Text <- $"无法关联目录。请检查路径和 plugin.json。{e.Message}"
            managerDiagnostic.Show("插件管理", "关联开发目录", string path, e.Message)

    and chooseManifest () =
        task {
            try
                let manifest = FilePickerFileType("插件清单 (plugin.json)", Patterns = [| "plugin.json" |])
                let! files = window.StorageProvider.OpenFilePickerAsync(
                    FilePickerOpenOptions(Title = "选择 plugin.json 并启用插件", FileTypeFilter = [| manifest |]))
                if files.Count > 0 then
                    let path = files[0].TryGetLocalPath()
                    if not (String.Equals(Path.GetFileName path, "plugin.json", StringComparison.OrdinalIgnoreCase)) then
                        invalidOp "请选择本地编译目录中的 plugin.json。"
                    addDirectory (Path.GetDirectoryName path) true
            with e ->
                feedback.Text <- $"无法选择插件清单。{e.Message}"
                managerDiagnostic.Show("插件管理", "选择插件清单", "plugin.json", e.Message)
        } |> ignore

    and uninstallTemporary id =
        task {
            try
                let! message = temporary.Uninstall(id, Threading.CancellationToken.None)
                feedback.Text <- message
                managerDiagnostic.Clear()
                if not (catalog.IsTemporary id) then
                    notices.Remove id |> ignore
                    renderRows()
            with e ->
                feedback.Text <- $"卸载临时版失败 · {e.Message}"
                managerDiagnostic.Show("插件管理", "卸载临时版", id, e.Message)
                refresh()
        } |> ignore

    and refresh () =
        let destination = current
        let pages = host.Pages
        for id in cache.Keys |> Seq.toArray do
            if pages |> List.exists (fun p -> p.Id = id) |> not then
                workspace.Remove id
                cache.Remove id |> ignore
        clearMenu menu navigationHandlers
        toolMenu.Items.Clear()
        let compact = window.ClientSize.Width < 760. || pages.Length > 7
        for page in pages do
            let item = ShellMenuItem(page.Title)
            let pageId = page.Id
            item.Tag <- pageId
            navigationHandlers.Add(item.Click.Subscribe(fun _ -> navigate pageId))
            if compact && not (page.Id.StartsWith("core.")) then toolMenu.Items.Add item |> ignore
            else menu.Items.Add item |> ignore
        if toolMenu.Items.Count > 0 then menu.Items.Add toolMenu |> ignore
        views.Items.Clear()
        for page in pages do
            let item = ShellMenuItem(page.Title, ToggleType = MenuItemToggleType.CheckBox, IsChecked = workspace.IsOpen page.Id)
            navigationHandlers.Add(item.Click.Subscribe(fun _ ->
                if workspace.IsOpen page.Id then workspace.Move(page.Id, "隐藏")
                else navigate page.Id))
            views.Items.Add item |> ignore
        menu.Items.Add views |> ignore
        layoutMenu.Items.Clear()
        for title, action in ["向左停靠","Left"; "向右停靠","Right"; "向上停靠","Top"; "向下停靠","Bottom"; "合并标签","合并标签"; "浮动","浮动"; "隐藏","隐藏"] do
            let item = ShellMenuItem(title)
            navigationHandlers.Add(item.Click.Subscribe(fun _ -> workspace.Move(current, action)))
            layoutMenu.Items.Add item |> ignore
        let reset = ShellMenuItem("恢复默认布局")
        navigationHandlers.Add(reset.Click.Subscribe(fun _ -> workspace.Reset()))
        layoutMenu.Items.Add reset |> ignore
        menu.Items.Add layoutMenu |> ignore
        home.Children.Clear()
        homeFirstAction <- None
        home.Children.Add(WorkspaceUi.title "开始调试")
        let cards = Grid(ColumnSpacing = 12., RowSpacing = 10.)
        let arrange width =
            let wide = width >= 740.
            cards.ColumnDefinitions <- ColumnDefinitions(if wide then "*,*,*,*" else "*")
            cards.RowDefinitions <- RowDefinitions(if wide then "Auto" else "Auto,Auto,Auto,Auto")
            cards.Children |> Seq.iteri (fun index card ->
                Grid.SetColumn(card, if wide then index else 0)
                Grid.SetRow(card, if wide then 0 else index))
        let group icon title description entries =
            let line = Grid(RowDefinitions = RowDefinitions("Auto,*,Auto"), RowSpacing = 10.)
            let glyph = PathIcon(Data = Media.Geometry.Parse icon, Width = 22., Height = 22.)
            let tile = Border(Width = 44., Height = 44., Child = glyph, VerticalAlignment = VerticalAlignment.Top)
            tile.Classes.Add "tool-tile"
            let heading = DockPanel()
            DockPanel.SetDock(tile, Dock.Left)
            tile.Margin <- Thickness(0., 0., 12., 0.)
            heading.Children.Add tile
            let name = WorkspaceUi.section title
            name.VerticalAlignment <- VerticalAlignment.Center
            heading.Children.Add name
            line.Children.Add heading
            let summary = TextBlock(Text = description, TextWrapping = Media.TextWrapping.Wrap)
            Grid.SetRow(summary, 1)
            line.Children.Add summary
            let commands = WrapPanel(Margin = Thickness(0., 3., 0., 0.))
            for label, plugins, page, tab in entries do
                let missing = plugins |> List.exists (host.Enabled >> not)
                let caption = if missing then $"启用并打开{label}" else $"打开{label}"
                let b = Button(Content = caption)
                if homeFirstAction.IsNone then homeFirstAction <- Some b
                b.Click.Add(fun _ -> openTask plugins page tab None)
                commands.Children.Add b
            Grid.SetRow(commands, 2)
            line.Children.Add commands
            cards.Children.Add(WorkspaceUi.surface line)
        group "M3,3 H21 V21 H3 Z M5,5 V19 H19 V5 Z M8,8 H16 V10 H8 Z M8,13 H13 V15 H8 Z" "DLL 工作台" "查看导出函数、准备调用，或沿依赖链查找缺失模块。" [
            "导出", ["dll.debugger"], "dll.debugger", "导出"
            "依赖", ["dll.debugger"; "dll.dependencies"], "dll.debugger", "依赖" ]
        group "M1,12 H6 L9,3 L13,18 L16,9 L18,12 H23 V14 H17 L16.5,13 L13,23 L9,9 L7.5,14 H1 Z" "API 监控" "选择要观察的函数，按线程和函数筛选调用记录。" [
            "监控", ["api.monitor"], "api.monitor", "" ]
        group "M2,5 L11,12 L2,19 V16 L7,12 L2,8 Z M12,17 H22 V19 H12 Z" "Web API" "编写 HTTP 请求，检查响应并回看发送历史。" [
            "请求", ["web.api"], "web.api", "" ]
        group "M2,3 H22 V17 H13 V20 H18 V22 H6 V20 H11 V17 H2 Z M4,5 V15 H20 V5 Z" "模拟设备" "接收通信数据，模拟设备响应。" [
            "模拟设备", ["devices"], "devices", "" ]
        arrange home.Bounds.Width
        cards.SizeChanged.Add(fun e ->
            if (e.NewSize.Width >= 740.) <> (cards.ColumnDefinitions.Count = 4) then arrange e.NewSize.Width)
        home.Children.Add cards
        home.Children.Add homeMessage
        home.Children.Add targetPicker
        home.Children.Add versionBar
        if manager.Children.Count > 0 then buildManager()
        for page in pages do
            if not (cache.ContainsKey page.Id) && workspace.NeedsMount page.Id then navigate page.Id
        current <- destination
        if current = "" then updateNavigation ""
        else navigate (if pages |> List.exists (fun p -> p.Id = current) then current else "core.manager")

    and buildManager () =
        manager.Children.Clear()
        let addButton (parent: Panel) title run =
            parent.Children.Add(button title run |> VirtualDom.create)
        manager.Children.Add(WorkspaceUi.title "插件管理")
        let devPanel = StackPanel(Spacing = 4.)
        let devStatus = TextBlock(TextWrapping = Media.TextWrapping.Wrap)
        let switch = CheckBox(Content = "插件开发模式", IsChecked = Nullable developer.Enabled)
        let copy = Button(Content = "复制 MCP 连接配置")
        let showDeveloper () =
            copy.IsEnabled <- developer.Running
            devStatus.Text <- if developer.Error <> "" then developer.Error elif developer.Running then "本机 MCP 服务运行中" else "本机 MCP 服务已关闭"
        switch.IsCheckedChanged.Add(fun _ ->
            try
                developer.SetEnabled(switch.IsChecked = Nullable true)
                showDeveloper()
            with e -> devStatus.Text <- e.Message)
        copy.Click.Add(fun _ ->
            task {
                try
                    do! window.Clipboard.SetTextAsync(developer.Configuration)
                    devStatus.Text <- "已复制本机 MCP 连接配置"
                with e -> devStatus.Text <- e.Message
            } |> ignore)
        showDeveloper()
        for c in [switch :> Control; copy; devStatus] do devPanel.Children.Add c
        let tools = WrapPanel()
        addButton tools "关联开发目录…" (fun () ->
            task {
                let! folders = window.StorageProvider.OpenFolderPickerAsync(FolderPickerOpenOptions(Title = "选择插件编译目录"))
                if folders.Count > 0 then addDirectory (folders[0].TryGetLocalPath()) false
            } |> ignore)
        addButton tools "加载插件包…" (fun () ->
            task {
                try
                    let! files = window.StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title = "选择本地插件 ZIP"))
                    if files.Count > 0 then
                        let! preview = System.Threading.Tasks.Task.Run(fun () -> PluginPackage.preview (files[0].TryGetLocalPath()))
                        let m = preview.Manifest
                        let version = if String.IsNullOrWhiteSpace m.Version then "未知" else m.Version
                        let existing = host.Plugins |> List.tryFind (fun p -> p.Id = m.Id)
                        let prior =
                            existing |> Option.map (fun p ->
                                let source =
                                    match catalog.Package p.Id, catalog.Directory p.Id with
                                    | Some package, _ -> $"外部 ZIP · {package.Source}"
                                    | _, Some path -> $"{catalog.Source p.Id} · {path}"
                                    | _ -> if p.Core then "随附核心" else "随附普通"
                                $"{p.Title} · 版本 {catalog.Version p.Id} · {source}") |> Option.defaultValue "无"
                        match catalog.Package m.Id with
                        | Some old when old.Hash = preview.Hash ->
                            filter.Text <- m.Id
                            feedback.Text <- "此包已安装。"
                        | _ ->
                            let dialog = Window(Title = "插件包预览", Width = 460., SizeToContent = SizeToContent.Height,
                                                WindowStartupLocation = WindowStartupLocation.CenterOwner)
                            let content = StackPanel(Spacing = 8., Margin = Thickness 16.)
                            content.Children.Add(TextBlock(Text = $"{m.Title} · {m.Id} · 版本 {version}\n{preview.Source}\n已有同 ID 插件 · {prior}", TextWrapping = Media.TextWrapping.Wrap))
                            addButton content "取消" (fun () -> dialog.Close(false))
                            addButton content (if (catalog.Package m.Id).IsSome then "替换并启用" else "加载并启用") (fun () -> dialog.Close(true))
                            dialog.Content <- content
                            let! ok = dialog.ShowDialog<bool>(window)
                            if ok then
                                let! proceed = continueChange m.Id "替换"
                                if proceed then
                                    try
                                        if (catalog.Package m.Id).IsSome then catalog.Replace(preview, refresh)
                                        else catalog.Install preview
                                        filter.Text <- m.Id
                                        feedback.Text <- $"已启用 · {m.Title}"
                                    finally refresh()
                with e ->
                    feedback.Text <- $"加载插件包失败。请检查 ZIP 和入口程序集。{e.Message}"
                    managerDiagnostic.Show("插件管理", "加载插件包", "本地 ZIP", e.Message)
            } |> ignore)
        manager.Children.Add tools
        manager.Children.Add feedback
        manager.Children.Add managerDiagnostic.Control
        let checks = StackPanel(Spacing = 4.)
        addButton checks "检查卸载" (fun () ->
            let count, pending = catalog.CheckUnloads()
            let waiting = if pending.IsEmpty then "无" else String.concat "、" pending
            feedback.Text <- $"已回收 {count} 个旧版本。仍待回收：{waiting}"
            managerDiagnostic.Show("插件管理", "检查卸载", "旧插件程序集", feedback.Text))
        manager.Children.Add(TextBlock(Text = "查找插件"))
        manager.Children.Add filter
        manager.Children.Add flat
        manager.Children.Add rows
        manager.Children.Add(TextBlock(Text = "本地插件编译目录"))
        manager.Children.Add folderInput
        addButton manager "添加目录" (fun () ->
            if String.IsNullOrWhiteSpace folderInput.Text then chooseManifest()
            else addDirectory (folderInput.Text.Trim()) false)
        manager.Children.Add(Expander(Header = "卸载诊断", Content = checks))
        manager.Children.Add(WorkspaceUi.section "插件开发")
        manager.Children.Add(WorkspaceUi.surface devPanel)
        renderRows()
    and renderRows () =
        rows.Children.Clear()
        let query = string filter.Text
        let plugins = host.Plugins
        let relations (p: Plugin) =
            catalog.Relations p.Id |> Option.orElseWith (fun () ->
                match p.Id with
                | "sample.workbench" | "dll.debugger" | "devices" -> Some ([p.Id], [])
                | id when protocols |> Array.exists (fun protocol -> protocol.Id=id) ->
                    Some ([], ["devices",p.Title+"（模拟协议）"])
                | "sample.actions" -> Some ([], ["sample.workbench", "选中项与摘要（菜单）"])
                | _ -> None)
        let matches (p: Plugin) =
            p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
        rows.Children.Add(TextBlock(Text = $"共 {plugins.Length} 个插件"))
        let mutable visibleRows = 0
        for plugin in plugins do
            let info = relations plugin
            let pages, targets = defaultArg info ([], [])
            let children = [
                for page in pages do
                    for child in plugins do
                        for target, title in relations child |> Option.map snd |> Option.defaultValue [] do
                            if target = page then yield page, child, title ]
            if matches plugin || (flat.IsChecked <> Nullable true && children |> List.exists (fun (_, c, _) -> matches c)) then
                let card = StackPanel(Spacing = 8.)
                let enabled = host.Enabled plugin.Id
                let source = if catalog.IsTemporary plugin.Id then "临时开发目录" elif plugin.Core then "随附核心" else catalog.Source plugin.Id
                let state = if plugin.Core then "固定加载" elif enabled then "已启用" else "已停用"
                let name = if plugin.Id.StartsWith("sample.") then plugin.Title + "（示例）" else plugin.Title
                let temporaryRow = if catalog.IsTemporary plugin.Id then catalog.Status |> List.tryFind (fun row -> row.Id = plugin.Id && row.Source = "temporary") else None
                let path = temporaryRow |> Option.map _.Origin |> Option.orElseWith (fun () -> catalog.Directory plugin.Id) |> Option.defaultValue "宿主内置"
                let version = temporaryRow |> Option.map _.Version |> Option.defaultValue (catalog.Version plugin.Id)
                let details = TextBox(IsReadOnly = true, TextWrapping = Media.TextWrapping.Wrap,
                                      Text = $"{plugin.Id} · {source} · 版本 {version}\n{path}")
                AutomationProperties.SetName(details, plugin.Id + " 详细信息")
                let detailPanel = StackPanel(Spacing = 6.)
                detailPanel.Children.Add details
                if info.IsNone then detailPanel.Children.Add(TextBlock(Text = "关系待识别"))
                let expanded = expandedPlugins.Contains plugin.Id || (query <> "" && not (matches plugin))
                let pageTitle id =
                    host.Pages |> List.tryFind (fun p -> p.Id = id) |> Option.map _.Title
                    |> Option.defaultValue (if id = plugin.Id then plugin.Title else id)
                for page in pages do
                    let links = children |> List.filter (fun (id, _, _) -> id = page)
                    detailPanel.Children.Add(TextBlock(Text = $"提供界面 · {pageTitle page} · {page}", TextWrapping = Media.TextWrapping.Wrap))
                    if flat.IsChecked <> Nullable true then
                        for _, child, title in links do
                            if not (catalog.IsTemporary child.Id) && (protocols |> Array.exists (fun p -> p.Id=child.Id)) then
                                let line = StackPanel(Orientation=Orientation.Horizontal,Spacing=12.)
                                let toggle = ToggleSwitch(IsChecked=Nullable(host.Enabled child.Id),OnContent="已启用",OffContent="已停用")
                                AutomationProperties.SetName(toggle,child.Title+"协议开关")
                                toggle.IsCheckedChanged.Add(fun _ -> change child.Id false)
                                line.Children.Add(TextBlock(Text=child.Title,Width=96.,VerticalAlignment=VerticalAlignment.Center))
                                line.Children.Add toggle
                                detailPanel.Children.Add line
                            else
                                addAction detailPanel $"{child.Title} · {title}" (fun () -> flat.IsChecked <- Nullable true; filter.Text <- child.Id)
                for target, title in targets do detailPanel.Children.Add(TextBlock(Text = $"{title} → {target}", TextWrapping = Media.TextWrapping.Wrap))
                let identity = StackPanel(Spacing = 3.)
                identity.Children.Add(WorkspaceUi.section name)
                identity.Children.Add(TextBlock(Text = $"{state}  ·  {source}", TextWrapping = Media.TextWrapping.Wrap))
                let commands = WrapPanel()
                if catalog.IsTemporary plugin.Id then
                    let uninstall = Button(Content = "卸载临时版")
                    AutomationProperties.SetName(uninstall, $"卸载临时版 {plugin.Title}")
                    uninstall.Click.Add(fun _ -> uninstallTemporary plugin.Id)
                    commands.Children.Add uninstall
                elif not plugin.Core then
                    let verb = if enabled then "停用" else "启用"
                    let command caption reload =
                        let action = Button(Content = caption)
                        AutomationProperties.SetName(action, $"{caption} {plugin.Title}")
                        action.Click.Add(fun _ -> change plugin.Id reload)
                        commands.Children.Add action
                    command verb false
                    if enabled && (catalog.Directory plugin.Id).IsSome then
                        command "重新加载" true
                if source.StartsWith("外部") && not (catalog.IsTemporary plugin.Id) then
                    let package = catalog.Package plugin.Id
                    let verb =
                        match package with
                        | Some item when item.PendingRemoval -> "重试卸载插件"
                        | Some _ -> "卸载插件"
                        | None -> "解除目录关联"
                    addAction commands (verb + "…") (fun () ->
                        task {
                            try
                                let dialog = Window(Title = verb, Width = 460., SizeToContent = SizeToContent.Height,
                                                    WindowStartupLocation = WindowStartupLocation.CenterOwner)
                                let body = StackPanel(Spacing = 8., Margin = Thickness 16.)
                                let scope = if package.IsSome then "清理受管副本" else "保留编译目录"
                                let affected =
                                    [ yield! pages
                                      yield! List.map snd targets
                                      for _, child, extension in children -> $"{child.Title} · {extension}" ]
                                    |> List.distinct |> String.concat "、"
                                body.Children.Add(TextBlock(Text = $"{plugin.Title} · {plugin.Id}\n界面与扩展 · {affected}\n{scope} · {path}", TextWrapping = Media.TextWrapping.Wrap))
                                addAction body "取消" (fun () -> dialog.Close(false))
                                addAction body ("确认" + verb) (fun () -> dialog.Close(true))
                                dialog.Content <- body
                                let! ok = dialog.ShowDialog<bool>(window)
                                if ok then
                                    let! proceed = continueChange plugin.Id verb
                                    if proceed then
                                        catalog.RemoveExternal(plugin.Id, refresh)
                                        for page in pages do workspace.Forget page
                                        filter.Text <- ""
                                        feedback.Text <- $"已{verb} · {plugin.Title}"
                            with e ->
                                feedback.Text <- $"{verb}未完成 · {path} · {e.Message}。处理后可重试。"
                                managerDiagnostic.Show("插件管理", verb, plugin.Id, e.Message)
                            refresh()
                        } |> ignore)
                let toggle = Primitives.ToggleButton(Content = "详情", IsChecked = Nullable expanded)
                AutomationProperties.SetName(toggle, name + "详情")
                detailPanel.IsVisible <- expanded
                toggle.IsCheckedChanged.Add(fun _ ->
                    let visible = toggle.IsChecked = Nullable true
                    if visible then expandedPlugins.Add plugin.Id |> ignore else expandedPlugins.Remove plugin.Id |> ignore
                    detailPanel.IsVisible <- visible)
                commands.Children.Add toggle
                let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), RowDefinitions = RowDefinitions("Auto,Auto"), ColumnSpacing = 12.)
                Grid.SetColumn(commands, 1)
                header.Children.Add identity
                header.Children.Add commands
                header.SizeChanged.Add(fun e ->
                    let compact = e.NewSize.Width < 560.
                    Grid.SetColumn(commands, if compact then 0 else 1)
                    Grid.SetRow(commands, if compact then 1 else 0)
                    header.RowSpacing <- if compact then 8. else 0.)
                card.Children.Add header
                card.Children.Add detailPanel
                visibleRows <- visibleRows + 1
                rows.Children.Add(WorkspaceUi.surface card)
                match notices.TryGetValue plugin.Id with
                | true, notice -> rows.Children.Add(TextBlock(Text = $"{plugin.Title} · {notice}", TextWrapping = Media.TextWrapping.Wrap))
                | _ -> ()
                for reason in host.Mismatches plugin.Id do
                    rows.Children.Add(TextBlock(Text = reason, TextWrapping = Media.TextWrapping.Wrap))
                    let report = DiagnosticPanel()
                    report.Show("插件管理", "匹配扩展契约", plugin.Id, reason)
                    rows.Children.Add report.Control

        if visibleRows = 0 then rows.Children.Add(TextBlock(Text = "没有匹配的插件。请更换名称或插件 ID。"))

    and addAction (panel: Panel) label run =
        panel.Children.Add(button label run |> VirtualDom.create)

    do
        use iconStream = Avalonia.Platform.AssetLoader.Open(Uri("avares://MyDebugTools/Assets/MyDebugTools.ico"))
        window.Icon <- WindowIcon(iconStream)
        let corePage description (page: Page) =
            host.Add {
                Id = page.Id; Title = page.Title; Core = true
                Create = fun () -> { new IDesktopPlugin with member _.Activate reg = PageDocumentation.describe reg page.Id description; reg.Page page }
            }
        workspace.Focused.Add(fun id ->
            if current <> id && (host.Pages |> List.exists (fun p -> p.Id = id)) then updateNavigation id)
        workspace.Closed.Add(fun id ->
            if current = id then updateNavigation (workspace.LastOpen |> Option.defaultValue ""))
        views.SubmenuOpened.Add(fun _ ->
            for page, item in Seq.zip host.Pages (views.Items |> Seq.cast<MenuItem>) do item.IsChecked <- workspace.IsOpen page.Id)
        pageArea.Focusable <- true
        targetPicker.Content <- targets window host openTask
        corePage "打开调试工具、选择 DLL 或进程并查看宿主更新" { Id = "core.home"; Title = "首页"; Create = fun () -> ScrollViewer(Content = home) }
        corePage "管理已安装插件、本地开发目录和 MCP 连接" { Id = "core.manager"; Title = "插件管理"; Create = fun () -> buildManager(); ScrollViewer(Content = manager) }
        host.Add { Id = "dll.debugger"; Title = "DLL 工作台"; Core = false; Create = fun () -> DllWorkbench.plugin window host dllRequests.Publish }
        host.Add { Id = "sample.workbench"; Title = "工作台"; Core = false; Create = fun () -> Workbench() }
        host.Add { Id = "sample.actions"; Title = "工作台扩展"; Core = false; Create = fun () -> WorkbenchActions() }
        host.Add { Id = "devices"; Title = "模拟设备"; Core = false; Create = fun () -> MyDebugTools.Devices.Plugin() }
        for protocol in protocols do
            host.Add { Id=protocol.Id; Title=protocol.Title; Core=false
                       Create=fun () -> MyDebugTools.Devices.Builtins.plugin protocol }
        let startupMessages = [
            try catalog.AddBundled(Path.Combine(AppContext.BaseDirectory, "plugins", "DllDependencies"))
            with e -> yield $"DLL 依赖：{e.Message}"
            try catalog.AddBundled(Path.Combine(AppContext.BaseDirectory, "plugins", "ApiMonitor"))
            with e -> yield $"API 监控：{e.Message}"
            try catalog.AddBundled(Path.Combine(AppContext.BaseDirectory, "plugins", "WebApi"))
            with e -> yield $"Web API：{e.Message}"
            try yield! catalog.Restore()
            with e -> yield e.Message
        ]
        feedback.Text <- String.concat Environment.NewLine startupMessages
        let layout = DockPanel()
        let navigation = DockPanel(LastChildFill = true)
        let brand = TextBlock(Text = "MyDebugTools", FontWeight = Media.FontWeight.SemiBold,
                              VerticalAlignment = VerticalAlignment.Center, Margin = Thickness(16., 0., 18., 0.))
        DockPanel.SetDock(brand, Dock.Left)
        navigation.Children.Add brand
        navigation.Children.Add menu
        brand.IsVisible <- window.Width >= 840.
        navigation.SizeChanged.Add(fun e -> brand.IsVisible <- e.NewSize.Width >= 840.)
        DockPanel.SetDock(navigation, Dock.Top)
        layout.Children.Add navigation
        DockPanel.SetDock(actionsMenu, Dock.Top)
        layout.Children.Add actionsMenu
        DockPanel.SetDock(actionResult, Dock.Bottom)
        layout.Children.Add actionResult
        let capture = Button(IsVisible = false)
        capture.Click.Add(fun _ -> navigate "api.monitor")
        let monitorState = Avalonia.Threading.DispatcherTimer(Interval = TimeSpan.FromSeconds 1.)
        monitorState.Tick.Add(fun _ ->
            let active = host.Monitor "api.monitor" |> Option.bind (fun session -> session.Target())
            capture.IsVisible <- active.IsSome
            active |> Option.iter (fun s -> capture.Content <- $"查看采集 · {s}"))
        monitorState.Start()
        DockPanel.SetDock(capture, Dock.Bottom)
        layout.Children.Add capture
        DockPanel.SetDock(updates.Bar, Dock.Bottom)
        layout.Children.Add updates.Bar
        layout.Children.Add pageArea
        window.Content <- layout
        window.KeyDown.Add(fun e ->
            if e.Key = Input.Key.Home && e.KeyModifiers = Input.KeyModifiers.Alt then
                navigate "core.home"
                homeFirstAction
                |> Option.iter (fun c -> c.Focus() |> ignore)
                e.Handled <- true)
        window.Closing.Add(fun e ->
            if not manager.IsEnabled then
                e.Cancel <- true
                closeAfterChange <- true
            elif not e.Cancel && (host.AffectedDevices "devices").Length>0 then
                e.Cancel <- true
                manager.IsEnabled <- false
                window.IsEnabled <- false
                task {
                    do! Threading.Tasks.Task.Yield()
                    try
                        do! host.StopDevices "devices"
                        manager.IsEnabled <- true
                        window.IsEnabled <- true
                        window.Close()
                    with ex ->
                        manager.IsEnabled <- true
                        window.IsEnabled <- true
                        closeAfterChange <- false
                        actionResult.Text <- "设备停止失败，请重试 · "+ex.GetBaseException().Message
                } |> ignore
            elif not e.Cancel then
                try workspace.Save(catalog.FormalEnabled, current)
                with ex ->
                    feedback.Text <- $"布局未能保存 · {ex.Message}"
                    eprintfn "%s" feedback.Text)
        window.Closed.Add(fun _ ->
            (developer :> IDisposable).Dispose()
            monitorState.Stop()
            workspace.Close()
            cache.Clear()
            clearMenu menu navigationHandlers
            clearMenu actionsMenu actionHandlers
            (host :> IDisposable).Dispose()
            catalog.ReleaseTemporarySnapshots()
            catalog.CheckUnloads() |> ignore)
        AutomationProperties.SetName(folderInput, "本地插件编译目录")
        AutomationProperties.SetName(filter, "查找插件")

        flat.IsCheckedChanged.Add(fun _ -> renderRows())
        filter.TextChanged.Add(fun _ -> renderRows())
        window.SizeChanged.Add(fun e ->
            if (e.PreviousSize.Width >= 760.) <> (e.NewSize.Width >= 760.) then refresh())
        try
            let enable id =
                if host.Plugins |> List.exists (fun p -> p.Id = id) then
                    try host.Enable id with e -> feedback.Text <- e.Message
            let lookup id =
                host.Pages |> List.tryFind (fun p -> p.Id = id) |> Option.map (fun page ->
                    let slot = Border()
                    slot.AttachedToVisualTree.Add(fun _ ->
                        if isNull slot.Child then
                            try slot.Child <- page.Create()
                            with e ->
                                slot.Child <- TextBlock(Text = $"无法打开{page.Title} · {e.Message}", TextWrapping = Media.TextWrapping.Wrap))
                    cache[id] <- slot
                    page.Title, (slot :> Control))
            current <- workspace.Restore(enable, lookup) |> Option.defaultValue current
            workspace.Forget "core.targets"
            if current = "core.targets" then
                current <- "core.home"
                targetPicker.IsExpanded <- true
        with e -> feedback.Text <- $"布局无法恢复，已使用默认工作区。{e.Message}"
        refresh()

    member private _.RefreshPlugins() = refresh()
