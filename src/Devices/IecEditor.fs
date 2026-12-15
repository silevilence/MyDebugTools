namespace MyDebugTools.Devices.Meter

open System
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open MyDebugTools.Devices
open MyDebugTools.Devices.Ui

module IecEditor =
    let label s = TextBlock(Text=s,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap)
    let input name width =
        let b = TextBox(Width=width,PlaceholderText=name)
        AutomationProperties.SetName(b,name)
        ToolTip.SetTip(b,name)
        b
    let choice name (items:string[]) =
        let c = ComboBox(ItemsSource=items,SelectedIndex=0)
        AutomationProperties.SetName(c,name)
        c
    let number (b:TextBox) lo hi = Config.number b.PlaceholderText lo hi b.Text

    // Changes are staged in the form until Apply, including removals.
    let editor title (saved:'a[]) describe (controls:Control list) load capture validate report =
        let items = ResizeArray<'a>(saved)
        let list = ComboBox(PlaceholderText=title,MinWidth=220.,MaxWidth=520.)
        AutomationProperties.SetName(list,title)
        let refresh () =
            list.ItemsSource <- Array.append [|"新增"+title|] (items |> Seq.map describe |> Seq.toArray)
            list.SelectedIndex <- 0
        list.SelectionChanged.Add(fun _ ->
            if list.SelectedIndex>0 then load (Some items[list.SelectedIndex-1])
            else load None)
        let save () =
            try
                let i = list.SelectedIndex-1
                let value = capture()
                let others = if i<0 then items.ToArray() else Array.removeAt i (items.ToArray())
                validate others value
                if i<0 then items.Add value else items[i] <- value
                refresh()
                report $"已暂存{title}，请点“应用设置”保存。"
            with e -> report e.Message
        let remove () =
            if list.SelectedIndex>0 then
                items.RemoveAt(list.SelectedIndex-1)
                refresh()
                report $"已移除{title}，请点“应用设置”保存。"
        refresh()
        let panel = stack [row [list;button ("暂存"+title) save;button ("移除"+title) remove];yield! controls]
        Expander(Header=title,Content=panel,HorizontalAlignment=HorizontalAlignment.Stretch),items.ToArray

    let binding (meter:Meter) =
        let source = input "源标识" 115.
        let field = input "字段序号（从 1 开始）" 65.
        let capture () =
            let id = Values.identifier source.Text
            let index = number field 1 188 - 1
            match meter.Find id with
            | Some r when index<r.Types.Length -> id,index,r.Types[index]
            | _ -> invalidOp "请检查源标识和字段序号。"
        let load id index =
            source.Text <- id
            field.Text <- string (index+1)
        row [label "源标识";source;label "字段";field],load,capture

    let mappings (meter:Meter) report =
        let ln = input "OBIS 逻辑名" 164.
        let name = input "对象名称" 125.
        let cls = choice "对象类" [|"Data";"Register"|]
        let scale = input "倍率指数" 74.
        let unit = input "单位编号" 75.
        let fields,setTarget,target = binding meter
        let load item =
            let m = defaultArg item (Obis.metadata 1 "" "")
            ln.Text <- m.Ln
            name.Text <- m.Label
            cls.SelectedIndex <- if m.Class=1 then 0 else 1
            setTarget m.Source m.Field
            scale.Text <- string m.Scale
            unit.Text <- string m.Unit
        let capture () =
            let id,index,kind = target()
            let register = cls.SelectedIndex=1
            {Class=(if register then 3 else 1);Ln=ln.Text;Label=name.Text;Source=id;Field=index;Kind=kind
             Scale=(if register then number scale -16 16 else 0);Unit=(if register then number unit 0 255 else 0)}
        let validate others m =
            Obis.validate (Array.append others [|m|])
            match Cosem.resolve meter m with
            | Ok _ -> ()
            | Error msg -> invalidOp msg
        editor "自定义映射" meter.Options.Iec.Mappings (fun m -> m.Ln+" · "+m.Label)
            [row [cls;ln;name];fields;row [label "Register 倍率指数";scale;label "单位编号";unit]
             label "源值按指定单位换算。例：220.1 V 选指数 -1、单位 35，报文值为 2201。"]
            load capture validate report
