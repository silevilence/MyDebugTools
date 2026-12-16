namespace MyDebugTools.Devices.Analysis

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Styling
open MyDebugTools.Contracts
open MyDebugTools.Devices.Ui

module internal AnalyzerDisplay =
    type Tone = { Text:IBrush; Fill:IBrush; Edge:IBrush }

    // Share the page's brushes so a live theme change preserves selection and scroll position.
    type Palette() =
        let brushes = ResizeArray<SolidColorBrush * Color * Color>()
        let color (light:string) (dark:string) =
            let day,night = Color.Parse light,Color.Parse dark
            let brush = SolidColorBrush(day)
            brushes.Add(brush,day,night)
            brush :> IBrush
        let tone (a,b,c) (x,y,z) = { Text=color a x; Fill=color b y; Edge=color c z }
        let states = Map.ofList [
            ParseStatus.Success,    tone ("#0F7A3D","#E6F4EB","#BFE0CB") ("#7DCE9F","#1E3328","#2F5240")
            ParseStatus.Partial,    tone ("#20529D","#E7EEFB","#C0D1EE") ("#9DBFF5","#1F2C44","#35507C")
            ParseStatus.Error,      tone ("#B3261E","#FBEAE9","#EFC2BF") ("#F1707B","#3A2226","#63343A")
            ParseStatus.Incomplete, tone ("#8A5B00","#FBF3DD","#E7D39A") ("#E8C368","#332B15","#5A4B1E")
            ParseStatus.Unknown,    tone ("#4E5C6E","#EDF1F6","#D3DCE6") ("#A9B6C6","#262E3B","#3E4A5C") ]
        member val Card = color "#FFFFFF" "#222936"
        member val Edge = color "#D5DEEA" "#465367"
        member val Tile = color "#E6EEFF" "#2D405F"
        member val Ink = color "#204C9D" "#BDDAFF"
        member val Text = color "#1C2530" "#E8EDF4"
        member val Muted = color "#5B6B7E" "#9CAAC0"
        member val Code = color "#F7F9FC" "#1C2330"
        member _.For status = states[status]
        member _.Follow (root:Control) =
            let refresh () =
                let dark = root.ActualThemeVariant=ThemeVariant.Dark
                for brush,day,night in brushes do brush.Color <- if dark then night else day
            root.ActualThemeVariantChanged.Add(fun _ -> refresh())
            refresh()

    let status = function
        | ParseStatus.Success -> "成功"
        | ParseStatus.Partial -> "部分解析"
        | ParseStatus.Error -> "帧错误"
        | ParseStatus.Incomplete -> "数据不完整"
        | ParseStatus.Unknown -> "未识别"

    let mono = FontFamily("Cascadia Mono, Consolas")
    let label text = TextBlock(Text=text,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center)
    let muted (p:Palette) text =
        let block = label text
        block.Foreground <- p.Muted
        block.FontSize <- 13.
        block
    let badge (tone:Tone) text =
        let caption = TextBlock(Text=text,FontSize=12.,Foreground=tone.Text)
        Border(Child=caption,Background=tone.Fill,BorderBrush=tone.Edge,BorderThickness=Thickness(1.),
               VerticalAlignment=VerticalAlignment.Center,CornerRadius=CornerRadius(4.),Padding=Thickness(6.,1.))
    let ruled (p:Palette) (child:Control) =
        Border(Child=child,BorderBrush=p.Edge,BorderThickness=Thickness(0.,0.,0.,1.))
    let private hand = lazy (new Cursor(StandardCursorType.Hand))
    let quiet (b:Button) =
        b.Background <- Brushes.Transparent
        b.BorderThickness <- Thickness(0.)
        b.BorderBrush <- Brushes.Transparent
        b.HorizontalContentAlignment <- HorizontalAlignment.Left
        b.Cursor <- hand.Value
        b.Padding <- Thickness(5.,3.)
        b
    let selectTab (p:Palette) active (tab:Button) =
        tab.Foreground <- if active then p.Text else p.Muted
        tab.FontWeight <- if active then FontWeight.SemiBold else FontWeight.Normal
        tab.BorderThickness <- Thickness(0.,0.,0.,2.)
        tab.BorderBrush <- if active then p.Ink else Brushes.Transparent
        tab.Padding <- Thickness(12.,6.)
        tab.Margin <- Thickness(0.)
        tab.CornerRadius <- CornerRadius(0.)
    let selectFilter (p:Palette) active (chip:Button) =
        chip.Background <- if active then p.Tile else p.Card
        chip.BorderBrush <- if active then p.Ink else p.Edge
        chip.FontWeight <- if active then FontWeight.SemiBold else FontWeight.Normal

    type Entry = { Status: ParseStatus option; Title:string; Meta:string; Summary:string }

    let summary (r:ParsedFrame) =
        let note key = r.Fields |> List.tryPick (fun f -> if f.Name=key then Some f.Note else None)
        match note "应用服务" with
        | Some name when name.StartsWith(r.Summary+" · ",StringComparison.Ordinal) ->
            match note "逻辑名（OBIS）" with
            | Some obis -> name+" · "+obis
            | None -> name
        | _ -> r.Summary

    let frameList (p:Palette) =
        let list = ListBox(MaxHeight=480.,VerticalAlignment=VerticalAlignment.Top,Background=p.Card,
                           BorderThickness=Thickness(0.),Padding=Thickness(0.))
        ScrollViewer.SetHorizontalScrollBarVisibility(list,Primitives.ScrollBarVisibility.Disabled)
        list.ContainerPrepared.Add(fun e ->
            let item = e.Container :?> ListBoxItem
            item.Padding <- Thickness(0.)
            item.Margin <- Thickness(0.)
            item.HorizontalContentAlignment <- HorizontalAlignment.Stretch)
        let highlight state edge =
            let style = Style(fun s -> s.OfType<ListBoxItem>().Class(state).Descendant().OfType<Border>().Class("frame-entry"))
            style.Setters.Add(Setter(Border.BackgroundProperty,p.Tile))
            style.Setters.Add(Setter(Border.BorderBrushProperty,edge))
            list.Styles.Add style
        highlight ":pointerover" p.Edge
        highlight ":selected" p.Ink
        let frame (entry:Entry) =
            let header = DockPanel()
            for kind in Option.toList entry.Status do
                let icon =
                    match kind with
                    | ParseStatus.Success -> "✓ " | ParseStatus.Error -> "× "
                    | ParseStatus.Partial -> "◐ " | ParseStatus.Incomplete -> "! " | ParseStatus.Unknown -> "? "
                let mark = badge (p.For kind) (icon+status kind)
                mark.Margin <- Thickness(0.,0.,7.,0.)
                DockPanel.SetDock(mark,Dock.Left)
                header.Children.Add mark
            let title = label entry.Title
            title.Foreground <- p.Text
            title.FontWeight <- FontWeight.SemiBold
            header.Children.Add title
            let lines = StackPanel(Spacing=4.)
            lines.Children.Add header
            lines.Children.Add(muted p entry.Meta)
            if entry.Summary<>"" then lines.Children.Add(muted p entry.Summary)
            let box = Border(Child=lines,Padding=Thickness(10.,8.,10.,8.),BorderThickness=Thickness(3.,0.,0.,0.))
            box.Classes.Add "frame-entry"
            ruled p box :> Control
        list.ItemTemplate <- Templates.FuncDataTemplate<Entry>(fun entry _ ->
            // Avalonia clears a recycled item's data before presenting the next filter.
            if isNull (box entry) then null else frame entry)
        list

    let tableRow (p:Palette) (a:Control) (b:Control) (c:Control) =
        let grid = Grid(ColumnDefinitions=ColumnDefinitions("1.1*,1.45*,2*"),ColumnSpacing=12.,Margin=Thickness(8.,5.))
        Grid.SetColumn(b,1)
        Grid.SetColumn(c,2)
        for item in [a;b;c] do grid.Children.Add item
        ruled p grid

    let tableHead p =
        let title text =
            let t = muted p text
            t.FontWeight <- FontWeight.SemiBold
            t
        tableRow p (title "帧域") (title "数据") (title "说明")

    let fieldRow (p:Palette) (name:string) (data:string) (note:string) problem focused jump =
        let key = muted p (name.Trim())
        let value = label data
        value.FontFamily <- mono
        value.FontSize <- 13.
        let desc = label note
        let info = WrapPanel()
        info.Children.Add desc
        let tag state title =
            let mark = badge (p.For state) title
            mark.Margin <- Thickness(6.,0.,0.,0.)
            info.Children.Add mark
        let plain = ParseStatus.Unknown
        let ok = ParseStatus.Success
        let derived = ParseStatus.Partial
        if name.StartsWith("  ",StringComparison.Ordinal) then
            key.Margin <- Thickness(12.,0.,0.,0.)
            key.Foreground <- p.Text
        match problem with
        | Some state -> desc.Foreground <- (p.For state).Text
        | None ->
            match key.Text with
            | "校验码" | "FCS" | "HCS" when note.Contains "校验成功" -> desc.Foreground <- (p.For ok).Text
            | "校验码" | "FCS" | "HCS" when note.Contains "帧错误" || note.Contains "校验失败" ->
                desc.Foreground <- (p.For ParseStatus.Error).Text
            | "版本" | "源端口" | "目的端口" | "载荷长度" | "格式域" | "地址域" | "长度域" -> tag plain "还原"
            | "起始符" | "结束符" | "LLC" | "分段数据" | "密文" -> tag plain "原始"
            | "数据标识" when not (note.Contains "未知") -> tag ok "标准目录"
            | "换算值" | "数据域" when not (data.Contains "•") -> tag derived "换算"
            | "应用服务" | "逻辑名（OBIS）" -> desc.Foreground <- p.Ink; desc.FontWeight <- FontWeight.SemiBold
            | _ when key.Text.StartsWith("位 ",StringComparison.Ordinal) ->
                desc.Foreground <- if note.StartsWith("1",StringComparison.Ordinal) then (p.For ok).Text else p.Muted
            | _ when data.Contains "•" -> tag plain "脱敏"
            | _ when data="解密值" -> desc.Foreground <- p.Ink
            | _ -> ()
        let cell =
            match jump with
            | Some action ->
                let link = button value action |> quiet
                Automation.AutomationProperties.SetName(link,name+" "+data)
                link.Background <- if focused then p.Tile else p.Code
                link.BorderBrush <- if focused then p.Ink else p.Edge
                link.BorderThickness <- Thickness(1.)
                link.Padding <- Thickness(6.,2.)
                link :> Control
            | None -> value :> Control
        let line = tableRow p key cell info
        for state in Option.toList problem do line.Background <- (p.For state).Fill
        line
