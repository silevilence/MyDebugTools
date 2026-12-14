module MyDebugTools.WebApi.Editor

open System
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media

type Events() =
    let handlers = ResizeArray<IDisposable>()
    member _.Watch(subscription) = handlers.Add subscription
    member _.Clear() =
        for handler in handlers do handler.Dispose()
        handlers.Clear()
    interface IDisposable with member this.Dispose() = this.Clear()

let named name (control: #Control) =
    AutomationProperties.SetName(control :> Control, name)
    control

let field name =
    let input = TextBox(PlaceholderText = name) |> named name
    input.Classes.Add "request-field"
    input
let value (field: TextBox) = if isNull field.Text then "" else field.Text
let multiline name =
    let box = field name
    box.AcceptsReturn <- true
    box.TextWrapping <- TextWrapping.Wrap
    box.MinHeight <- 76.
    box

let choice name (items: string array) =
    ComboBox(ItemsSource = items, SelectedIndex = 0) |> named name

let button (events: Events) caption action =
    let control = Button(Content = caption)
    events.Watch(control.Click.Subscribe(fun _ -> action()))
    control

let browseFile events (target: TextBox) =
    let pick () = task {
        let window = TopLevel.GetTopLevel(target)
        let! files = window.StorageProvider.OpenFilePickerAsync(Platform.Storage.FilePickerOpenOptions(Title = "选择请求文件"))
        if files.Count > 0 then target.Text <- Platform.Storage.StorageProviderExtensions.TryGetLocalPath(files[0])
    }
    button events "选择文件…" (fun () -> pick() |> ignore)

let stack (controls: Control list) =
    let panel = StackPanel(Spacing = 8.)
    for control in controls do panel.Children.Add control
    panel

let row (controls: Control list) =
    let panel = WrapPanel()
    for control in controls do
        control.Margin <- Thickness(0., 0., 6., 4.)
        panel.Children.Add control
    panel

let tab title (content: Control) =
    TabItem(Header = title, FontSize = 15., Content = ScrollViewer(Content = content, Padding = Thickness(2., 4.)))

type MethodPicker(events: Events) =
    let methods = [| "GET"; "POST"; "PUT"; "PATCH"; "DELETE"; "HEAD"; "OPTIONS"; "TRACE"; "CONNECT" |]
    let picker = choice "HTTP 方法" (Array.append methods [| "自定义" |])
    let custom = field "自定义方法"
    do
        picker.Width <- 116.
        custom.IsVisible <- false
        events.Watch(picker.SelectionChanged.Subscribe(fun _ ->
            custom.IsVisible <- picker.SelectedIndex = methods.Length))
    member _.Picker = picker
    member _.Custom = custom
    member _.Value
        with get() = if custom.IsVisible then (value custom).Trim() else string picker.SelectedItem
        and set verb =
            let index = Array.tryFindIndex ((=) verb) methods
            picker.SelectedIndex <- defaultArg index methods.Length
            custom.Text <- if index.IsSome then "" else verb

type Parameters() =
    let panel = StackPanel(Spacing = 10.)
    let entries = ResizeArray<(unit -> Parameter * Argument) * Events>()
    let clear () =
        for _, handlers in entries do (handlers :> IDisposable).Dispose()
        entries.Clear()

    let add (p: Parameter) initial =
        let handlers = new Events()
        let input title width text =
            let box = field title
            box.Width <- width
            box.Text <- text
            box
        let name = input "参数名" Double.NaN p.Name
        let actual = input "实参" Double.NaN initial
        let defaultValue = input "默认值" 140. p.DefaultValue
        let mutable previousDefault = p.DefaultValue
        handlers.Watch(defaultValue.GetObservable(TextBox.TextProperty).Subscribe(fun next ->
            if value actual = previousDefault then actual.Text <- next
            previousDefault <- next))
        let typeName = input "类型" 100. p.TypeName
        let description = input "说明" 180. p.Description
        let required = CheckBox(Content = "必填", IsChecked = Nullable p.Required)
        let location = choice "位置" [| "查询"; "路径"; "请求头"; "正文"; "文件" |]
        let browse = browseFile handlers actual
        let toggleBrowse () = browse.IsVisible <- string location.SelectedItem = "文件"
        handlers.Watch(location.SelectionChanged.Subscribe(fun _ -> toggleBrowse()))
        toggleBrowse()
        location.SelectedItem <- p.Location
        let read () =
            let key = (value name).Trim()
            let position = string location.SelectedItem
            { Name = key; Location = position; TypeName = value typeName; Required = required.IsChecked.GetValueOrDefault()
              Description = value description; DefaultValue = value defaultValue },
            { Name = key; Location = position; Value = value actual }
        let fields = Grid(ColumnDefinitions = ColumnDefinitions("Auto,2*,3*,Auto,Auto"), ColumnSpacing = 6.)
        let details = stack [
            row [stack [TextBlock(Text = "保存的默认值"); defaultValue]; stack [TextBlock(Text = "类型"); typeName]
                 required; stack [TextBlock(Text = "说明"); description]] ]
        details.IsVisible <- false
        let toggle = Primitives.ToggleButton(Content = "定义") |> named "参数定义"
        handlers.Watch(toggle.IsCheckedChanged.Subscribe(fun _ -> details.IsVisible <- toggle.IsChecked.GetValueOrDefault()))
        let line = stack [fields; browse; details]
        let entry = read, handlers
        let remove () =
            entries.Remove entry |> ignore
            panel.Children.Remove line |> ignore
            (handlers :> IDisposable).Dispose()
        let column title (control: Control) =
            let group = stack [TextBlock(Text = title); control]
            group.Spacing <- 3.
            group :> Control
        [column "位置" location; column "参数名" name; column "本次实参" actual; toggle; button handlers "移除" remove]
        |> List.iteri (fun i c ->
            Grid.SetColumn(c, i)
            c.VerticalAlignment <- VerticalAlignment.Bottom
            fields.Children.Add c)
        panel.Children.Add line
        entries.Add entry
    member _.Content(events) =
        let create = button events "添加参数" (fun () ->
            add { Name = ""; Location = "查询"; TypeName = "string"; Required = false; Description = ""; DefaultValue = "" } "")
        stack [panel; row [create; TextBlock(Text = "路径参数使用 {参数名} 占位", VerticalAlignment = VerticalAlignment.Center)]]
    member _.Load(items) =
        clear()
        panel.Children.Clear()
        items |> Array.iter (fun p -> add p p.DefaultValue)
    member _.DraftValues() = entries |> Seq.map (fun (read, _) -> (snd (read())).Value) |> Seq.toArray
    member _.LoadDraft(items, values) =
        clear()
        panel.Children.Clear()
        Array.iter2 add items values
    member _.Definitions() = entries |> Seq.map (fun (read, _) -> fst (read())) |> Seq.toArray
    member _.Read() =
        entries |> Seq.map (fun (read, _) ->
            let p, arg = read()
            if p.Name = "" then invalidOp "请填写参数名或移除空行"
            if p.Required && arg.Value = "" then invalidOp $"请填写必填参数 {p.Name}"
            arg) |> Seq.toArray
    interface IDisposable with member _.Dispose() = clear()
