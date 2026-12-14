namespace MyDebugTools.WebApi

open Avalonia
open Avalonia.Controls
open Avalonia.Media
open MyDebugTools.Contracts
open MyDebugTools.WebApi.Editor

type ResponseView(events: Events) =
    let headers = multiline "响应头"
    let raw = multiline "响应原文"
    let code = SyntaxEditor(IsReadOnly = true) |> named "格式化响应"
    let preview = StackPanel(Spacing = 6.)
    let message = TextBlock(TextWrapping = TextWrapping.Wrap)
    let subject = SelectableTextBlock(FontWeight = FontWeight.SemiBold, Text = "尚未发送请求。", TextWrapping = TextWrapping.Wrap)
    let host = ContentControl()
    let mutable media = ""
    let original = button events "原文" (fun () -> host.Content <- raw; message.Text <- "")
    let formatted = button events "格式化视图" (fun () ->
        let result =
            if media = ".json" then Presentation.formatJson (value raw) |> Result.mapError _.Message
            else Presentation.formatXml (value raw)
        match result with
        | Ok text -> code.SetLanguage(media); code.Text <- text; host.Content <- code; message.Text <- ""
        | Error msg -> host.Content <- raw; message.Text <- msg)
    let html = button events "静态预览" (fun () ->
        message.Text <- ""
        preview.Children.Clear()
        for tag, text in Presentation.htmlBlocks (value raw) do
            let block = SelectableTextBlock(Text = text, TextWrapping = TextWrapping.Wrap)
            if tag.StartsWith("h") then
                block.FontSize <- if tag = "h1" then 24. else 18.
                block.FontWeight <- FontWeight.Bold
            if tag = "li" then block.Text <- "• " + text
            if tag = "pre" then block.FontFamily <- FontFamily("Consolas")
            preview.Children.Add block
        host.Content <- preview)
    let showHeaders = button events "响应头" (fun () -> host.Content <- headers; message.Text <- "")
    let modes = [original; formatted; html; showHeaders]
    let selectMode (chosen: Button) =
        for b in modes do
            if b = chosen then b.Classes.Add("accent") else b.Classes.Remove("accent") |> ignore
    let result = stack [ row [original; formatted; html; showHeaders]; message; host ]
    do
        events.Watch(message.GetObservable(TextBlock.TextProperty).Subscribe(fun text -> message.IsVisible <- not (System.String.IsNullOrEmpty text)))
        for b in modes do events.Watch(b.Click.Subscribe(fun _ -> selectMode b))
        result.IsVisible <- false
        headers.FontFamily <- FontFamily("Consolas")
        headers.IsReadOnly <- true
        raw.IsReadOnly <- true
        raw.FontFamily <- FontFamily("Consolas")
        formatted.IsVisible <- false
        html.IsVisible <- false
        host.Content <- raw
    member _.Content = stack [subject; result]
    member _.Reset() =
        subject.Text <- "尚未发送请求。"
        result.IsVisible <- false
        host.Content <- raw
        headers.Text <- ""
        raw.Text <- ""
        code.Text <- ""
        preview.Children.Clear()
    member _.Show(reply: Reply, request: string) =
        selectMode original
        subject.Text <- $"{request} · {reply.Summary} · {reply.ElapsedMs} ms"
        result.IsVisible <- reply.Status.IsSome
        media <- Presentation.language reply.MediaType
        headers.Text <- reply.Headers
        raw.Text <- reply.Raw
        message.Text <- if reply.Status.IsSome && reply.Raw = "" then "此响应没有正文。" else ""
        formatted.IsVisible <- media = ".json" || media = ".xml"
        html.IsVisible <- (media = ".html")
        host.Content <- raw
        code.Text <- ""
        preview.Children.Clear()
