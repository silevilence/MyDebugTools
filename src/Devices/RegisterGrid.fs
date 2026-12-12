namespace MyDebugTools.Devices.Modbus

open System
open System.Collections.Generic
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media

/// Only materialize rows visible in the viewport, regardless of the address range.
type RegisterGrid(bank:Registers,report:string -> unit) =
    let lineHeight = 34.
    let columns = "34,100,1.3*,101,92,1.15*,62"
    let mutable area = bank.Editing.Area
    let mutable filter = 0
    let mutable search = ""
    let mutable rows = bank.Query(area,filter,search)
    let checkedRows = SortedSet<int>()
    let mutable anchor = -1
    let mutable revision = bank.Revision
    let mutable drawing = false
    let mutable typing = false
    let mutable redraw = ignore
    let mutable reload = ignore
    let mutable size = 3
    let table = Grid(RowDefinitions=RowDefinitions("29,*"),ColumnDefinitions=ColumnDefinitions("*,15"),
                     MinWidth=590.,MinHeight=29.+lineHeight*2.,Focusable=true)
    let header = Grid(ColumnDefinitions=ColumnDefinitions(columns))
    let body = StackPanel(ClipToBounds=true)
    let view = Canvas(ClipToBounds=true)
    let empty = TextBlock(Text="没有符合条件的寄存器",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center)
    let scroll = ScrollBar(Orientation=Orientation.Vertical,SmallChange=1.,AllowAutoHide=false,Width=15.)
    let selectAll = CheckBox(MinWidth=0.,MinHeight=0.,HorizontalAlignment=HorizontalAlignment.Center)
    let status = TextBlock(FontSize=12.,Opacity=0.8,VerticalAlignment=VerticalAlignment.Center)
    let tint (color:string) = SolidColorBrush(Color.Parse color) :> IBrush
    let selected = tint "#282AABB0"
    let current = tint "#1837A9FF"
    let stripe = tint "#0C808080"
    let flash = tint "#557BC85E"
    let rule = tint "#398D9BAA"
    let add (grid:Grid) index (control:Control) =
        Grid.SetColumn(control,index)
        grid.Children.Add control
    let named (control:Control) text = AutomationProperties.SetName(control,text)
    let top () = int (Math.Round scroll.Value)
    let setTop index = scroll.Value <- Math.Clamp(float index,0.,scroll.Maximum)
    let choose (t:Target) =
        if bank.Editing<>t then bank.Select(t.Area,t.Address)
    let attempt action =
        report ""
        try action()
        with e -> report e.Message
    let submit (t:Target) name value =
        if not drawing then
            attempt (fun () ->
                bank.Apply [|{Target=t;Name=name;Value=value}|]
                reload())
            redraw()
    let makeRow () =
        let mutable bound : Target option = None
        let mutable lastValue = ""
        let mutable until = 0L
        let row = Grid(ColumnDefinitions=ColumnDefinitions(columns),Height=lineHeight)
        let mark = CheckBox(MinWidth=0.,MinHeight=0.,HorizontalAlignment=HorizontalAlignment.Center)
        let addr = Button(Background=Brushes.Transparent,BorderThickness=Thickness 0.,Padding=Thickness(5.,0.),
                          HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Center)
        let combo items =
            ComboBox(ItemsSource=items,MinWidth=0.,MinHeight=0.,FontSize=13.,Height=29.,Margin=Thickness(2.,0.),
                     HorizontalAlignment=HorizontalAlignment.Stretch,Padding=Thickness(6.,2.))
        let format,order = combo RegisterValue.formats,combo RegisterValue.orders
        let dash = TextBlock(Text="—",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Opacity=0.6)
        let bit = TextBlock(Text="位",Margin=Thickness(9.,0.),VerticalAlignment=VerticalAlignment.Center)
        let watch = Button(MinHeight=0.,Height=27.,Padding=Thickness(7.,2.),FontSize=12.,
                           HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center)
        let field isName =
            let box = TextBox(MinWidth=0.,MinHeight=0.,Height=30.,FontSize=13.,Padding=Thickness(6.,3.),
                              Background=Brushes.Transparent,BorderThickness=Thickness 0.,
                              VerticalContentAlignment=VerticalAlignment.Center)
            if isName then box.PlaceholderText <- "—"
            let mutable original = ""
            let mutable editing = false
            let commit () =
                if editing then
                    editing <- false
                    typing <- false
                    match bound with
                    | Some t when box.Text<>original ->
                        if isName then submit t (Some box.Text) None
                        else submit t None (Some box.Text)
                    | _ -> redraw()
            box.GotFocus.Add(fun _ ->
                if not drawing then
                    bound |> Option.iter choose
                    original <- box.Text
                    editing <- true
                    typing <- true
                    redraw())
            box.DoubleTapped.Add(fun _ -> box.SelectAll())
            box.LostFocus.Add(fun _ -> commit())
            box.KeyDown.Add(fun e ->
                if e.Key=Key.Escape || e.Key=Key.Enter then
                    if e.Key=Key.Escape then
                        editing <- false
                        typing <- false
                    table.Focus() |> ignore
                    redraw()
                    e.Handled <- true)
            let display text =
                if not editing && box.Text<>text then box.Text <- text
            box,display
        let name,setName = field true
        let value,setValue = field false
        add row 0 mark
        add row 1 addr
        add row 2 name
        add row 3 format
        add row 3 bit
        add row 4 order
        add row 4 dash
        add row 5 value
        add row 6 watch
        body.Children.Add(Border(Child=row,BorderBrush=rule,BorderThickness=Thickness(0.,0.,0.,1.),Height=lineHeight))
        let mutable shift = false
        mark.AddHandler(InputElement.PointerPressedEvent,(fun _ (e:PointerPressedEventArgs) ->
            shift <- e.KeyModifiers.HasFlag KeyModifiers.Shift),Avalonia.Interactivity.RoutingStrategies.Tunnel)
        let check (t:Target) enabled =
            let a = if shift && anchor>=0 then min anchor t.Address else t.Address
            let b = if shift && anchor>=0 then max anchor t.Address else t.Address
            let update address =
                if enabled then checkedRows.Add address |> ignore
                else checkedRows.Remove address |> ignore
            if a=b then update a
            else for n in rows do if n>=a && n<=b then update n
            shift <- false
            anchor <- t.Address
            choose t
            redraw()
        mark.IsCheckedChanged.Add(fun _ ->
            if not drawing then bound |> Option.iter (fun t -> check t (mark.IsChecked=Nullable true)))
        addr.Click.Add(fun _ -> bound |> Option.iter (fun t -> check t (not (checkedRows.Contains t.Address))))
        watch.Click.Add(fun _ ->
            bound |> Option.iter (fun t ->
                choose t
                bank.Watch()
                redraw()))
        format.SelectionChanged.Add(fun _ ->
            if not drawing && format.SelectedIndex>=0 then
                bound |> Option.iter (fun t ->
                    let f = format.SelectedIndex
                    submit {t with Format=f;Order=if f<3 then 0 else t.Order} None None))
        order.SelectionChanged.Add(fun _ ->
            if not drawing && order.SelectedIndex>=0 then
                bound |> Option.iter (fun t -> submit {t with Order=order.SelectedIndex} None None))
        fun index (t:Target option) ->
            row.IsVisible <- t.IsSome
            let previous = bound
            bound <- t
            match t with
            | None -> ()
            | Some item ->
                let a = item.Address
                let checkedRow = checkedRows.Contains a
                let monitored = bank.Monitor=item
                let text = bank.Reading item
                if previous<>t then until <- 0L
                elif text<>lastValue then until <- Environment.TickCount64+850L
                lastValue <- text
                mark.IsChecked <- Nullable checkedRow
                addr.Content <- RegisterSheet.address item
                setName (bank.Name item)
                setValue text
                format.IsVisible <- item.Area>2
                bit.IsVisible <- not format.IsVisible
                format.SelectedIndex <- item.Format
                order.IsVisible <- (RegisterValue.width item=2)
                dash.IsVisible <- not order.IsVisible
                order.SelectedIndex <- item.Order
                watch.Content <- if monitored then "监控中" else "监控"
                watch.Background <- if monitored then selected else Brushes.Transparent
                watch.BorderBrush <- if monitored then Brushes.LightSeaGreen :> IBrush else rule
                value.Background <- if until>Environment.TickCount64 then flash else Brushes.Transparent
                row.Background <-
                    if checkedRow then selected
                    elif bank.Editing=item then current
                    elif index%2=1 then stripe
                    else Brushes.Transparent
                if previous<>t then
                    named mark $"选择地址 {a}"
                    named name $"名称 {a}"
                    named value $"当前值 {a}"
                    named format $"类型 {a}"
                    named order $"字节顺序 {a}"
                    named watch $"监控地址 {a}"

    let pool = ResizeArray<int -> Target option -> unit>()
    let paint () =
        if not drawing then
            drawing <- true
            try
                while pool.Count<size do pool.Add(makeRow())
                scroll.ViewportSize <- float size
                scroll.LargeChange <- float size
                scroll.Maximum <- float (max 0 (rows.Length-size))
                empty.IsVisible <- rows.Length=0
                selectAll.IsEnabled <- rows.Length>0
                selectAll.IsChecked <-
                    if checkedRows.Count=0 then Nullable false
                    elif checkedRows.Count=rows.Length then Nullable true
                    else Nullable()
                for i in 0..pool.Count-1 do
                    let index = top()+i
                    let target = if i<size && index<rows.Length then Some(bank.Resolve(area,rows[index])) else None
                    pool[i] index target
                status.Text <- $"共 {rows.Length} 项 · 已选 {checkedRows.Count}"
            finally drawing <- false
    let query () =
        revision <- bank.Revision
        rows <- bank.Query(area,filter,search)
        if checkedRows.Count>0 then checkedRows.IntersectWith rows
        paint()
    let move n =
        if view.IsKeyboardFocusWithin then table.Focus() |> ignore
        setTop n
        paint()
    let selectEvery enabled =
        checkedRows.Clear()
        if enabled then checkedRows.UnionWith rows
        paint()
    do
        redraw <- paint
        reload <- query
        view.Children.Add body
        header.Background <- stripe
        add header 0 selectAll
        named selectAll "全选筛选结果"
        for i,title in ["地址";"名称";"类型";"字节顺序";"当前值";"监控"] |> List.indexed do
            add header (i+1) (TextBlock(Text=title,Margin=Thickness(6.,0.),FontSize=12.,Opacity=0.82,
                                        FontWeight=FontWeight.SemiBold,VerticalAlignment=VerticalAlignment.Center))
        table.Children.Add header
        for c in [view :> Control;empty;scroll] do
            Grid.SetRow(c,1)
            table.Children.Add c
        Grid.SetColumn(scroll,1)
        named scroll "滚动寄存器"
        selectAll.IsCheckedChanged.Add(fun _ ->
            if not drawing then selectEvery (selectAll.IsChecked=Nullable true))
        scroll.ValueChanged.Add(fun _ ->
            if not drawing then
                if view.IsKeyboardFocusWithin then table.Focus() |> ignore
                paint())
        table.PointerWheelChanged.Add(fun e ->
            if not e.Handled && e.Delta.Y<>0. then
                move (top()-3*sign e.Delta.Y)
                e.Handled <- true)
        table.KeyDown.Add(fun e ->
            if table.IsFocused then
                match e.Key with
                | Key.PageUp -> move (top()-size); e.Handled <- true
                | Key.PageDown -> move (top()+size); e.Handled <- true
                | Key.Up -> move (top()-1); e.Handled <- true
                | Key.Down -> move (top()+1); e.Handled <- true
                | _ -> ())
        view.SizeChanged.Add(fun e ->
            body.Width <- e.NewSize.Width
            size <- max 2 (int (e.NewSize.Height/lineHeight))
            paint())
        paint()
        move (Array.BinarySearch(rows,bank.Editing.Address))

    member _.Control = table
    member _.Status = status
    member _.Count = checkedRows.Count
    member _.CheckAll() = selectEvery true
    member _.Selection =
        if checkedRows.Count>0 then checkedRows |> Seq.map (fun a -> bank.Resolve(area,a)) |> Seq.toArray
        elif rows.Length>0 && bank.Editing.Address>=rows[top()] && bank.Editing.Address<=rows[min (rows.Length-1) (top()+size-1)] && Array.BinarySearch(rows,bank.Editing.Address)>=0 then [|bank.Editing|]
        elif rows.Length>0 then [|bank.Resolve(area,rows[top()])|]
        else [||]
    member _.Filter(kind,f,text) =
        area <- kind
        filter <- f
        search <- text
        checkedRows.Clear()
        anchor <- -1
        query()
        move 0
    member _.Locate(address) =
        let address = bank.Resolve(area,address).Address
        let index = Array.BinarySearch(rows,address)
        if index<0 then invalidOp "当前筛选结果中没有该地址"
        bank.Select(area,address)
        move index
    member _.Reload() = query()
    member _.Refresh() =
        if filter=2 && revision<>bank.Revision && not typing then query()
        else paint()
