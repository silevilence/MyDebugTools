namespace MyDebugTools.WebApi

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open MyDebugTools.Contracts
open MyDebugTools.WebApi.Editor

type Definitions(events: Events, dir: string, capture: unit -> Definition, apply: Definition -> unit,
                 values: unit -> string array * string, restoreValues: Definition -> string array * string -> unit,
                 report: string -> unit) =
    let folder = field "目录"
    let title = field "接口名称"
    let search = field "搜索接口"
    let rows = new Events()
    let collapsed = Collections.Generic.HashSet<string>()
    let tree = StackPanel(Spacing = 4.)
    let showEditor = Event<unit>()
    let mutable saved: Definition array = [||]
    let mutable id = ""
    let snapshot () = { capture() with Id = id; Folder = value folder; Title = value title }, values()
    let mutable baseline = snapshot()
    let draftList = StackPanel(Spacing = 4.)
    let confirm = StackPanel(Spacing = 4., IsVisible = false)
    let mutable pending = ignore
    let remove = Button(Content = "删除", IsVisible = false) |> named "删除接口"
    let warning = TextBlock(TextWrapping = TextWrapping.Wrap)
    let deletion = StackPanel(Spacing = 4., IsVisible = false)
    let run action () = try action() with e -> report e.Message

    let replace action =
        showEditor.Trigger()
        deletion.IsVisible <- false
        pending <- ignore
        confirm.IsVisible <- false
        if baseline = snapshot() then action()
        else
            pending <- action
            confirm.IsVisible <- true

    let load (d: Definition) =
        id <- if saved |> Array.exists (fun item -> item.Id = d.Id) then d.Id else ""
        remove.IsVisible <- id <> ""
        folder.Text <- d.Folder
        title.Text <- d.Title
        apply d
        baseline <- snapshot()

    let displayFolder f = if f = "" then "根目录" else f
    let rec render () =
        rows.Clear()
        tree.Children.Clear()
        let query = (value search).Trim()
        let matches (s: string) = s.Contains(query, StringComparison.OrdinalIgnoreCase)
        let groups =
            saved
            |> Array.filter (fun d -> matches d.Title || matches d.Url || matches d.Folder || matches d.Method)
            |> Array.groupBy _.Folder |> Array.sortBy fst
        if groups.Length = 0 then
            let text = if saved.Length = 0 then "还没有接口。填写名称和地址后，点击「保存」。" else "没有匹配的接口。"
            tree.Children.Add(TextBlock(Text = text, TextWrapping = TextWrapping.Wrap, Margin = Thickness(2., 8.)))
        for path, definitions in groups do
            let group = StackPanel(Spacing = 2.)
            for d in definitions |> Array.sortBy _.Title do
                let text = $"{d.Method}  {d.Title}"
                let label = TextBlock(Text = text, TextTrimming = TextTrimming.CharacterEllipsis)
                let item = Button(Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                                  HorizontalContentAlignment = HorizontalAlignment.Left) |> named text
                ToolTip.SetTip(item, $"{text}\n{d.Url}")
                if d.Id = id then item.Classes.Add "accent"
                rows.Watch(item.Click.Subscribe(fun _ -> replace (fun () ->
                    load d
                    report $"已打开 · {d.Title}"
                    render())))
                group.Children.Add item
            let branch = Expander(Header = displayFolder path, Content = group, IsExpanded = (query <> "" || not (collapsed.Contains path)),
                                  HorizontalAlignment = HorizontalAlignment.Stretch, Padding = Thickness(6.))
            if query = "" then
                rows.Watch(branch.GetObservable(Expander.IsExpandedProperty).Subscribe(fun expanded ->
                    if expanded then collapsed.Remove path |> ignore else collapsed.Add path |> ignore))
            tree.Children.Add branch

    let save () =
        deletion.IsVisible <- false
        let d = { capture() with Id = id; Title = (value title).Trim(); Folder = (value folder).Trim() }
        if String.IsNullOrWhiteSpace d.Title then
            title.Focus() |> ignore
            invalidOp "请填写接口名称"
        if String.IsNullOrWhiteSpace d.Method then invalidOp "请填写自定义方法"
        if d.Parameters |> Array.exists (fun p -> String.IsNullOrWhiteSpace p.Name) then invalidOp "请填写参数名或移除空行"
        let result = Library.save dir d
        id <- result.Id
        folder.Text <- result.Folder
        title.Text <- result.Title
        remove.IsVisible <- true
        baseline <- snapshot()
        saved <- Library.list dir
        collapsed.Remove result.Folder |> ignore
        search.Text <- ""
        render()
        report $"已保存 · {result.Title}"

    let complete keep =
        if keep then
            let d, args = snapshot()
            let name = if String.IsNullOrWhiteSpace d.Title then d.Url else d.Title
            let label = $"草稿 {draftList.Children.Count + 1} · {d.Method} {name}"
            let resume = button events label (fun () -> replace (fun () ->
                load d
                restoreValues d args
                render()
                report "已恢复草稿"))
            resume.HorizontalAlignment <- HorizontalAlignment.Stretch
            resume.HorizontalContentAlignment <- HorizontalAlignment.Left
            resume.Content <- TextBlock(Text = label, TextTrimming = TextTrimming.CharacterEllipsis)
            draftList.Children.Add(named label resume)
        confirm.IsVisible <- false
        let action = pending
        pending <- ignore
        action()

    let newRequest = button events "新建请求" (fun () -> replace (fun () ->
        load Library.blank
        render()
        report "临时请求"))
    let saveButton = button events "保存" (run save)
    let showList = Button(Content = "接口管理", IsVisible = false)
    let switch = Button(IsVisible = false)
    let identity = Grid(ColumnDefinitions = ColumnDefinitions("Auto,Auto,2*,3*,Auto,Auto"), ColumnSpacing = 6.)
    let heading = WorkspaceUi.section "接口管理"
    do
        events.Watch rows
        heading.VerticalAlignment <- VerticalAlignment.Center
        search.PlaceholderText <- "搜索名称、地址或方法"
        folder.PlaceholderText <- "目录（可选）"
        title.PlaceholderText <- "接口名称（临时请求）"
        ToolTip.SetTip(folder, "输入已有或新目录，留空保存到根目录")
        ToolTip.SetTip(saveButton, "保存接口和参数默认值  Ctrl+S")
        [showList :> Control; switch; folder; title; saveButton; remove] |> List.iteri (fun i c ->
            Grid.SetColumn(c, i)
            identity.Children.Add c)
        events.Watch(confirm.GetObservable(Visual.IsVisibleProperty).Subscribe(fun visible -> identity.IsEnabled <- not visible))
        confirm.Children.Add(TextBlock(Text = "当前请求有未保存的改动。"))
        confirm.Children.Add(row [button events "取消切换" (fun () -> pending <- ignore; confirm.IsVisible <- false)
                                  button events "保留草稿并继续" (fun () -> complete true)
                                  button events "放弃改动并继续" (fun () -> complete false)])
        events.Watch(remove.Click.Subscribe(fun _ ->
            let d = saved |> Array.find (fun d -> d.Id = id)
            warning.Text <- $"删除「{displayFolder d.Folder} / {d.Title}」？当前输入将保留为临时请求。"
            deletion.IsVisible <- true))
        deletion.Children.Add warning
        deletion.Children.Add(row [
            button events "取消删除" (fun () -> deletion.IsVisible <- false)
            button events "确认删除" (run (fun () ->
                Library.delete dir id
                id <- ""
                remove.IsVisible <- false
                deletion.IsVisible <- false
                saved <- Library.list dir
                render()
                report "接口已删除，当前输入已保留为临时请求。")) ])
        events.Watch(search.TextChanged.Subscribe(fun _ -> render()))
        run (fun () -> saved <- Library.list dir; render()) ()

    member _.Sidebar = stack [WorkspaceUi.commandLine heading newRequest; search; draftList; tree]
    member _.Header = stack [identity; confirm; deletion]
    member _.SwitchView = switch
    member _.ShowList = showList
    member _.ShowEditor = showEditor.Publish
    member _.Save() = if identity.IsEnabled then run save ()
    member _.Source =
        saved |> Array.tryFind (fun d -> d.Id = id)
        |> Option.map (fun d -> String.concat "/" ([ d.Folder; d.Title ] |> List.filter ((<>) "")))
        |> Option.defaultValue "临时请求"
