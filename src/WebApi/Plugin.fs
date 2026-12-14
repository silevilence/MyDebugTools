namespace MyDebugTools.WebApi

open System
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open MyDebugTools.Contracts
open MyDebugTools.WebApi.Editor

module private Layout =
    let requestLine (events: Events) (methodBox: ComboBox) (url: TextBox) (action: Control) =
        let line = Grid(ColumnSpacing = 6., RowSpacing = 4.)
        for control in [methodBox :> Control; url; action] do line.Children.Add control
        let arrange compact =
            line.ColumnDefinitions <- ColumnDefinitions(if compact then "*,Auto" else "Auto,*,Auto")
            line.RowDefinitions <- RowDefinitions(if compact then "Auto,Auto" else "Auto")
            Grid.SetRow(methodBox, if compact then 1 else 0)
            Grid.SetColumn(url, if compact then 0 else 1)
            Grid.SetColumnSpan(url, if compact then 2 else 1)
            Grid.SetRow(action, if compact then 1 else 0)
            Grid.SetColumn(action, if compact then 1 else 2)
        arrange false
        events.Watch(line.SizeChanged.Subscribe(fun e ->
            let compact = e.NewSize.Width < 340.
            if compact <> (line.ColumnDefinitions.Count = 2) then arrange compact))
        line

    let workspace (events: Events) (definitions: Definitions) (toolbar: StackPanel) (request: TabControl) (results: TabControl) =
        let grid = Grid(ColumnDefinitions = ColumnDefinitions("224,*"), ColumnSpacing = 12.)
        let editor = DockPanel()
        let sidebar = definitions.Sidebar
        let library = WorkspaceUi.surface (ScrollViewer(Content = sidebar))
        library.Padding <- Thickness(10.)
        let showList = definitions.ShowList
        let back = Button(Content = "返回请求", IsVisible = false)
        sidebar.Children.Insert(0, back)
        let mutable compact = false
        let display browsing =
            library.IsVisible <- not compact || browsing
            editor.IsVisible <- not compact || not browsing
            back.IsVisible <- compact
            showList.IsVisible <- compact
        events.Watch(showList.Click.Subscribe(fun _ -> display true))
        events.Watch(back.Click.Subscribe(fun _ -> display false))
        events.Watch(definitions.ShowEditor.Subscribe(fun () -> display false))
        let scroll = ScrollViewer(Content = toolbar)
        DockPanel.SetDock(scroll, Dock.Top)
        editor.Children.Add scroll
        let split = Grid(RowDefinitions = RowDefinitions("*,6,*"))
        let divider = GridSplitter(ResizeDirection = GridResizeDirection.Rows, HorizontalAlignment = HorizontalAlignment.Stretch)
        split.RowDefinitions[0].MinHeight <- 68.
        split.RowDefinitions[2].MinHeight <- 68.
        [request :> Control; divider; results] |> List.iteri (fun i control ->
            Grid.SetRow(control, i)
            split.Children.Add control)
        // Keep both tab controls mounted. Switching views must preserve editor
        // focus, scroll positions and automation peers when a pane is resized.
        let switch = definitions.SwitchView
        let showResults show =
            let combined = switch.IsVisible
            request.IsVisible <- not combined || not show
            results.IsVisible <- not combined || show
            switch.Content <- if show then "编辑请求" else "查看响应"
        events.Watch(switch.Click.Subscribe(fun _ -> showResults request.IsVisible))
        events.Watch(definitions.ShowEditor.Subscribe(fun () -> showResults false))
        editor.Children.Add split
        grid.Children.Add library
        grid.Children.Add editor
        Grid.SetColumn(editor, 1)
        events.Watch(grid.SizeChanged.Subscribe(fun e ->
            let combined = e.NewSize.Height < 375.
            if combined <> switch.IsVisible then
                switch.IsVisible <- combined
                divider.IsVisible <- not combined
                Grid.SetRow(results, if combined then 0 else 2)
                Grid.SetRowSpan(request, if combined then 3 else 1)
                Grid.SetRowSpan(results, if combined then 3 else 1)
                showResults false
            scroll.MaxHeight <- max 70. (e.NewSize.Height - 130.)
            let narrow = e.NewSize.Width < 650.
            if narrow <> compact then
                compact <- narrow
                grid.ColumnDefinitions <- ColumnDefinitions(if compact then "*" else "224,*")
                Grid.SetColumn(editor, if compact then 0 else 1)
                display false))
        grid, editor, showResults

type Plugin() =
    interface IDesktopPlugin with
        member _.Activate registry =
            let events = new Events()
            let dataDir = Library.directory()
            let sender = new Sender(dataDir)
            registry.Own events
            registry.Own sender

            let outlet = PanelOutlet("HTTP 响应")
            PageDocumentation.describe registry "web.api.response" "查看 HTTP 响应"
            PageDocumentation.describe registry "web.api" "编辑接口并发送 HTTP 请求"
            registry.Page { Id = "web.api.response"; Title = "HTTP 响应"; Create = fun () -> outlet.Companion }
            registry.Page {
                Id = "web.api"; Title = "Web API"
                Create = fun () ->
                    let methodBox = MethodPicker(events)
                    let url = field "URL"
                    url.PlaceholderText <- "输入请求地址，例如 https://example.com/api"
                    let timeout = field "超时秒数"
                    timeout.Text <- "30"
                    timeout.Width <- 64.
                    let parameters = new Parameters()
                    registry.Own parameters
                    let body = BodyEditor(events)
                    let diagnosis = DiagnosticPanel()
                    let status = TextBlock(TextWrapping = TextWrapping.Wrap)
                    let report msg =
                        status.Text <- msg
                        status.IsVisible <- not (String.IsNullOrEmpty msg)
                    report ""
                    let responseView = ResponseView(events)
                    outlet.Set(ScrollViewer(Content = responseView.Content))
                    let results = TabControl()
                    let response = TabItem(Header = "响应", FontSize = 15., Content = outlet.Inline)
                    let tabs = TabControl()
                    let paramsContent = stack [parameters.Content(events)]
                    let paramsTab = tab "参数" paramsContent
                    let bodyTab = tab "正文" body.Content
                    let back = button events "返回正文" (fun () -> tabs.SelectedItem <- bodyTab)
                    back.IsVisible <- false
                    paramsContent.Children.Insert(0, back)
                    events.Watch(body.EditFields.Subscribe(fun () -> back.IsVisible <- true; tabs.SelectedItem <- paramsTab))
                    let capture () =
                        { Library.blank with Method = methodBox.Value; Url = value url
                                             Parameters = parameters.Definitions(); Body = body.Read() }
                    let mutable revision = 0
                    let apply (d: Definition) =
                        revision <- revision + 1
                        methodBox.Value <- d.Method
                        timeout.Text <- "30"
                        back.IsVisible <- false
                        diagnosis.Clear()
                        responseView.Reset()
                        results.SelectedIndex <- 0
                        url.Text <- d.Url
                        parameters.Load d.Parameters
                        body.Load d.Body
                        tabs.SelectedItem <- paramsTab
                    let definitions = Definitions(events, dataDir, capture, apply, (fun () -> parameters.DraftValues(), value timeout),
                                                  (fun d (args, seconds) -> parameters.LoadDraft(d.Parameters, args); timeout.Text <- seconds), report)
                    let settings = row [TextBlock(Text = "超时（秒）", VerticalAlignment = VerticalAlignment.Center); timeout]
                    for item in [paramsTab; bodyTab; tab "设置" settings] do tabs.Items.Add item |> ignore
                    let history = HistoryView(events, dataDir, report)
                    let logTab = tab "请求日志" history.Content
                    results.Items.Add response |> ignore
                    results.Items.Add logTab |> ignore
                    events.Watch(results.SelectionChanged.Subscribe(fun e ->
                        if e.Source = results && results.SelectedItem = logTab then history.Refresh()))
                    results.SelectedIndex <- 0
                    tabs.SelectedIndex <- 0
                    let mutable current: CancellationTokenSource option = None
                    let sendButton = Button(Content = "发送")
                    let cancel = button events "取消请求" (fun () -> current |> Option.iter (fun c -> c.Cancel()))
                    let action = Panel()
                    action.Children.Add sendButton
                    action.Children.Add cancel
                    let busy sending =
                        sendButton.IsVisible <- not sending
                        cancel.IsVisible <- sending
                    busy false
                    let toolbar = stack [
                        definitions.Header
                        Layout.requestLine events methodBox.Picker url action
                        methodBox.Custom
                        status; diagnosis.Control
                    ]
                    let layout, editor, showResults = Layout.workspace events definitions toolbar tabs results
                    let send () = task {
                        let subject () =
                            let host =
                                match Uri.TryCreate(value url, UriKind.Absolute) with
                                | true, uri when uri.Scheme = "http" || uri.Scheme = "https" -> uri.Authority
                                | _ -> "无有效 HTTP 地址"
                            $"{methodBox.Value} · {host}"
                        let requestSubject = subject()
                        diagnosis.Clear()
                        try
                            if String.IsNullOrWhiteSpace methodBox.Value then invalidOp "请填写自定义方法"
                            match Uri.TryCreate((value url).Trim(), UriKind.Absolute) with
                            | true, uri when uri.Scheme = "http" || uri.Scheme = "https" -> ()
                            | _ -> invalidOp "请输入有效的 HTTP 或 HTTPS 地址"
                            let args = parameters.Read()
                            let payload = body.Read()
                            let sentRevision = revision
                            let methodName, address, source = methodBox.Value, value url, definitions.Source
                            let seconds =
                                match Int32.TryParse(value timeout) with
                                | true, s when s >= 1 && s <= 86400 -> s
                                | _ -> invalidOp "超时秒数须在 1 至 86400 之间"
                            use stop = new CancellationTokenSource()
                            current <- Some stop
                            busy true
                            showResults true
                            results.SelectedItem <- response
                            responseView.Reset()
                            report "正在发送…"
                            try
                                let! reply = sender.Send(methodName, address, args, payload, source, TimeSpan.FromSeconds(float seconds), stop.Token)
                                if sentRevision = revision then
                                    report (if results.SelectedItem = logTab then $"{reply.Summary} · {reply.ElapsedMs} ms" else "")
                                    if reply.Status.IsNone then
                                        diagnosis.Show("Web API", "发送请求", requestSubject, reply.Summary)
                                    responseView.Show(reply, methodName + " " + address)
                            finally
                                current <- None
                                busy false
                        with e ->
                            report e.Message
                            let reason = if e :? InvalidOperationException && e.Message.StartsWith("请") then e.Message.Split('：')[0] else $"{e.GetType().Name} · 输入校验失败 · 0x{e.HResult:X8}"
                            diagnosis.Show("Web API", "准备请求", requestSubject, reason)
                    }
                    let submit () = if current.IsNone then send() |> ignore
                    events.Watch(sendButton.Click.Subscribe(fun _ -> submit()))
                    sendButton.Classes.Add("accent")
                    ToolTip.SetTip(sendButton, "发送请求  Ctrl+Enter")
                    events.Watch(editor.KeyDown.Subscribe(fun e ->
                        match e.Key, e.KeyModifiers with
                        | Key.S, KeyModifiers.Control -> definitions.Save(); e.Handled <- true
                        | Key.Enter, KeyModifiers.Control -> submit(); e.Handled <- true
                        | Key.Enter, KeyModifiers.None when url.IsFocused -> submit(); e.Handled <- true
                        | _ -> ()))
                    layout
            }
