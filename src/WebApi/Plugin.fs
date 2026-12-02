namespace MyDebugTools.WebApi

open System
open System.Threading
open Avalonia.Controls
open Avalonia.Media
open MyDebugTools.Contracts
open MyDebugTools.WebApi.Editor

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
                    let methodBox = field "HTTP 方法"
                    methodBox.Width <- 112.
                    methodBox.Text <- "GET"
                    let url = field "URL"
                    let timeout = field "超时秒数"
                    timeout.Text <- "30"
                    timeout.Width <- 64.
                    let parameters = new Parameters()
                    registry.Own parameters
                    let body = BodyEditor(events)
                    let diagnosis = DiagnosticPanel()
                    let status = TextBlock(TextWrapping = TextWrapping.Wrap)
                    let responseView = ResponseView(events)
                    outlet.Set(ScrollViewer(Content = responseView.Content))
                    let response = TabItem(Header = "响应", Content = outlet.Inline)
                    let tabs = TabControl()
                    let paramsContent = stack [parameters.Content(events)]
                    let paramsTab = tab "参数" paramsContent
                    let bodyTab = tab "正文" body.Content
                    let back = button events "返回正文" (fun () -> tabs.SelectedItem <- bodyTab)
                    back.IsVisible <- false
                    paramsContent.Children.Insert(0, back)
                    body.EditFields.Add(fun () -> back.IsVisible <- true; tabs.SelectedItem <- paramsTab)
                    let capture () =
                        { Library.blank with Method = value methodBox; Url = value url
                                             Parameters = parameters.Definitions(); Body = body.Read() }
                    let apply (d: Definition) =
                        methodBox.Text <- d.Method
                        url.Text <- d.Url
                        parameters.Load d.Parameters
                        body.Load d.Body
                        tabs.SelectedItem <- paramsTab
                    let definitions = Definitions(events, capture, apply, (fun () -> parameters.DraftValues(), value timeout),
                                                  (fun d (args, seconds) -> parameters.LoadDraft(d.Parameters, args); timeout.Text <- seconds),
                                                  fun msg -> status.Text <- msg)
                    tabs.Items.Add(paramsTab) |> ignore
                    tabs.Items.Add(bodyTab) |> ignore
                    tabs.Items.Add(tab "接口定义" definitions.Content) |> ignore
                    tabs.Items.Add response |> ignore
                    let history = HistoryView(events, dataDir, fun msg -> status.Text <- msg)
                    let logTab = tab "请求日志" history.Content
                    tabs.Items.Add(logTab) |> ignore
                    events.Watch(tabs.SelectionChanged.Subscribe(fun e ->
                        if e.Source = tabs && tabs.SelectedItem = logTab then history.Refresh()))
                    tabs.SelectedIndex <- 0
                    let mutable current: CancellationTokenSource option = None
                    let sendButton = Button(Content = "发送")
                    let cancel = button events "取消请求" (fun () -> current |> Option.iter (fun c -> c.Cancel()))
                    cancel.IsEnabled <- false
                    let send () = task {
                        let subject () =
                            let host =
                                match Uri.TryCreate(value url, UriKind.Absolute) with
                                | true, uri when uri.Scheme = "http" || uri.Scheme = "https" -> uri.Authority
                                | _ -> "无有效 HTTP 地址"
                            $"{value methodBox} · {host}"
                        let requestSubject = subject()
                        diagnosis.Clear()
                        try
                            let args = parameters.Read()
                            let payload = body.Read()
                            let methodName, address, source = value methodBox, value url, definitions.Source
                            let seconds =
                                match Int32.TryParse(value timeout) with
                                | true, s when s >= 1 && s <= 86400 -> s
                                | _ -> invalidOp "超时秒数须在 1 至 86400 之间"
                            use stop = new CancellationTokenSource()
                            current <- Some stop
                            sendButton.IsEnabled <- false
                            cancel.IsEnabled <- true
                            status.Text <- "正在发送…"
                            try
                                let! reply = sender.Send(methodName, address, args, payload, source, TimeSpan.FromSeconds(float seconds), stop.Token)
                                status.Text <- $"{reply.Summary} · {reply.ElapsedMs} ms"
                                if reply.Status.IsNone then
                                    diagnosis.Show("Web API", "发送请求", requestSubject, reply.Summary)
                                responseView.Show(reply, methodName + " " + address)
                            finally
                                current <- None
                                cancel.IsEnabled <- false
                                sendButton.IsEnabled <- true
                        with e ->
                            status.Text <- e.Message
                            let reason = if e :? InvalidOperationException && e.Message.StartsWith("请") then e.Message.Split('：')[0] else $"{e.GetType().Name} · 输入校验失败 · 0x{e.HResult:X8}"
                            diagnosis.Show("Web API", "准备请求", requestSubject, reason)
                    }
                    events.Watch(sendButton.Click.Subscribe(fun _ -> send() |> ignore))
                    sendButton.Classes.Add("accent")
                    let requestLine = Grid(ColumnSpacing = 6., RowSpacing = 4.)
                    for control in [methodBox :> Control; url; sendButton] do requestLine.Children.Add control
                    let arrange compact =
                        requestLine.ColumnDefinitions <- ColumnDefinitions(if compact then "*,Auto" else "Auto,*,Auto")
                        requestLine.RowDefinitions <- RowDefinitions(if compact then "Auto,Auto" else "Auto")
                        Grid.SetRow(methodBox, if compact then 1 else 0)
                        Grid.SetColumn(url, if compact then 0 else 1)
                        Grid.SetColumnSpan(url, if compact then 2 else 1)
                        Grid.SetRow(sendButton, if compact then 1 else 0)
                        Grid.SetColumn(sendButton, if compact then 1 else 2)
                        methodBox.Width <- if compact then System.Double.NaN else 96.
                    arrange false
                    events.Watch(requestLine.SizeChanged.Subscribe(fun e ->
                        let compact = e.NewSize.Width < 360.
                        if compact <> (requestLine.ColumnDefinitions.Count = 2) then arrange compact))
                    let toolbar = stack [
                        definitions.Label
                        requestLine
                        row [ TextBlock(Text = "超时（秒）", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center); timeout
                              cancel; button events "查看响应" (fun () -> tabs.SelectedItem <- response) ]
                        status; diagnosis.Control
                    ]
                    let layout = DockPanel()
                    let scroll = ScrollViewer(Content = toolbar)
                    DockPanel.SetDock(scroll, Dock.Top)
                    layout.Children.Add scroll
                    layout.Children.Add tabs
                    events.Watch(layout.SizeChanged.Subscribe(fun e ->
                        scroll.MaxHeight <- max 56. (e.NewSize.Height * 0.55)))
                    layout
            }
