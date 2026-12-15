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

    let field caption (control:Control) =
        let block = stack [label caption;control]
        control.HorizontalAlignment <- HorizontalAlignment.Left
        block.Spacing <- 4.
        block

    let hint text =
        let note = label text
        note.FontSize <- 13.
        note.Opacity <- 0.82
        note

    // Compare with the loaded form so untouched defaults never create a new entry.
    let rec private inputs (control:Control) = seq {
        match control with
        | :? TextBox as b -> yield string b.Text
        | :? ComboBox as c -> yield string c.SelectedIndex
        | :? CheckBox as c -> yield string c.IsChecked
        | :? Panel as p -> for child in p.Children do yield! inputs child
        | _ -> ()
    }

    let private editable title (saved:'a[]) describe (form:StackPanel) load capture validate report =
        let items = ResizeArray<'a>(saved)
        let list = ComboBox(MinWidth=200.,MaxWidth=330.)
        AutomationProperties.SetName(list,title)
        let mutable index = -1
        let mutable baseline = [||]
        let mutable loading = false
        let dirty () = Seq.toArray (inputs form) <> baseline
        let remove = Button(Content="移除本项")
        let restore () =
            load (if index<0 then None else Some items[index])
            baseline <- Seq.toArray (inputs form)
            remove.IsEnabled <- index>=0
        let refresh target =
            loading <- true
            index <- target
            list.ItemsSource <- Array.append [|"新增"+title|] (items |> Seq.map describe |> Seq.toArray)
            list.SelectedIndex <- index+1
            restore()
            loading <- false
        let read () =
            let result = items.ToArray()
            if not (dirty()) then result
            else
                let value = capture()
                validate (if index<0 then result else Array.removeAt index result) value
                if index<0 then Array.append result [|value|] else Array.updateAt index value result
        let keep () =
            try
                if not (dirty()) && index<0 then invalidOp $"请先填写要新增的{title}。"
                let next = read()
                items.Clear()
                items.AddRange next
                refresh -1
                report $"已保留{title}修改。全部改好后点“应用设置”。"
            with e -> report e.Message
        list.SelectionChanged.Add(fun _ ->
            if not loading && list.SelectedIndex<>index+1 then
                if dirty() then
                    list.SelectedIndex <- index+1
                    report "本项有修改。请先点“保留并新增”或“还原本项”，再切换。"
                else
                    index <- list.SelectedIndex-1
                    restore()
                    report "")
        remove.Click.Add(fun _ ->
            if dirty() then report "本项有修改。要删除它，请先点“还原本项”。"
            elif index>=0 then
                items.RemoveAt index
                refresh -1
                report $"已移除{title}。点“应用设置”生效，点“取消”可放弃本次全部修改。")
        refresh (if items.Count=0 then -1 else 0)
        stack [row [list;button "保留并新增" keep;button "还原本项" (fun () -> restore();report "已还原本项。");remove];form],read

    let editor readOnly title (saved:'a[]) describe (controls:Control list) load capture validate report =
        let form = stack controls
        if not readOnly then editable title saved describe form load capture validate report
        elif saved.Length=0 then stack [hint $"没有配置{title}。"],(fun () -> saved)
        else
            let view = choice title (Array.map describe saved)
            let show () = if view.SelectedIndex>=0 then load (Some saved[view.SelectedIndex])
            form.IsEnabled <- false
            view.SelectionChanged.Add(fun _ -> show())
            show()
            stack [view;form],(fun () -> saved)

    let binding (meter:Meter) =
        let fields =
            [|for r in meter.Rows do
                for i,kind in Array.indexed r.Types do
                    (r.Id,i,kind),$"{r.Id}  {r.Name}  ·  字段 {i+1}  {kind}"|]
        let picker = choice "标识与字段" (Array.map snd fields)
        picker.MaxWidth <- 420.
        let capture () =
            if picker.SelectedIndex<0 then invalidOp "请选择标识与字段。如果列表为空，请先返回标识表添加数据标识。"
            fst fields[picker.SelectedIndex]
        let load id index =
            picker.PlaceholderText <-
                if fields.Length=0 then "请先在标识表中添加标识"
                elif id="" then "选择标识与字段"
                else $"找不到 {id} 的字段 {index+1}，请重新选择"
            picker.SelectedIndex <- fields |> Array.tryFindIndex (fun ((key,i,_),_) -> key=id && i=index) |> Option.defaultValue -1
        picker,load,capture

    let mappings (meter:Meter) report =
        let ln = input "OBIS 逻辑名" 170.
        let name = input "对象名称" 178.
        let cls = choice "对象类" [|"数据 Data";"寄存器 Register"|]
        let scale = input "倍率指数" 92.
        let unit = input "单位编号" 96.
        let fields,setTarget,target = binding meter
        let registerOptions = stack [
            row [field "倍率指数" scale;field "单位编号" unit]
            hint "常用单位有 30（Wh）、33（A）、35（V）、44（Hz）。模拟值为 220.1 V 时，填指数 -1、单位 35，主站读到 2201。"]
        let update () = registerOptions.IsVisible <- cls.SelectedIndex=1
        cls.SelectionChanged.Add(fun _ -> update())
        let load item =
            let m = defaultArg item (Obis.metadata 1 "" "")
            ln.Text <- m.Ln
            name.Text <- m.Label
            cls.SelectedIndex <- if m.Class=1 then 0 else 1
            setTarget m.Source m.Field
            scale.Text <- string m.Scale
            unit.Text <- string m.Unit
            update()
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
        editor meter.Running "自定义映射" meter.Options.Iec.Mappings (fun m -> m.Ln+" · "+m.Label)
            [hint "将标识表中的一个字段提供给主站。OBIS 用 6 段数字表示，例如 1.0.99.1.0.255。"
             row [field "对象类" cls;field "OBIS 逻辑名" ln;field "对象名称" name]
             field "读取哪个字段" fields;registerOptions]
            load capture validate report

    let levels = [|"禁止";"免密及以上";"LLS 及以上";"仅 HLS"|]

    let objectPicker objects (ln:TextBox) =
        let picker = choice "从目录选择 OBIS" (objects |> Array.map (fun (m:Mapping) -> m.Ln+" · "+m.Label))
        picker.SelectedIndex <- -1
        picker.MaxWidth <- 370.
        picker.PlaceholderText <- "从目录选择 OBIS"
        picker.SelectionChanged.Add(fun _ ->
            if picker.SelectedIndex>=0 then
                ln.Text <- objects[picker.SelectedIndex].Ln
                picker.SelectedIndex <- -1)
        picker

    let permissions (meter:Meter) report =
        let ln = input "权限目标 OBIS" 180.
        let attr = choice "属性" [|"1 · 逻辑名";"2 · 值或目录";"3 · 倍率与单位"|]
        let write = choice "SET 权限" levels
        let access = choice "GET 权限" levels
        let update () =
            write.IsEnabled <- attr.SelectedIndex=1 && ln.Text<>Obis.serial && ln.Text<>Obis.directory
            if not write.IsEnabled then write.SelectedIndex <- 0
        ln.PropertyChanged.Add(fun e -> if e.Property=TextBox.TextProperty then update())
        attr.SelectionChanged.Add(fun _ -> update())
        let load item =
            let r = defaultArg item {Ln="";Attribute=2;Read=1;Write=0}
            ln.Text <- r.Ln
            attr.SelectedIndex <- r.Attribute-1
            write.SelectedIndex <- r.Write
            access.SelectedIndex <- r.Read
            update()
        let capture () =
            if not (Obis.validLn ln.Text) then invalidOp "请选择目录中的对象，或输入 6 段 OBIS 数字，每段为 0 至 255，用点分隔。"
            {Ln=ln.Text;Attribute=attr.SelectedIndex+1;Read=access.SelectedIndex;Write=write.SelectedIndex}
        editor meter.Running "属性权限" meter.Options.Iec.Rules (fun r -> $"{r.Ln} · 属性 {r.Attribute}")
            [hint "IEC 默认允许读取，禁止写入。只可写入数值、字节或时钟。这里的权限不影响 DL/T 645。"
             row [field "目标 OBIS" ln;field "从已应用的目录选取" (objectPicker (Cosem.objects meter) ln)]
             row [field "属性" attr;field "读取 GET" access;field "写入 SET" write]]
            load capture (fun others r -> Obis.validateRules (Array.append others [|r|])) report

    let masters (meter:Meter) report =
        let id = input "主站地址" 83.
        let caller = input "主站系统标题" 185.
        let responder = input "电表系统标题" 185.
        let suite = CheckBox(Content="使用 Suite 0 加密并校验报文")
        let block = input "全局加密密钥（Hex）" 205.
        let authKey = input "认证密钥（Hex）" 205.
        let tx = input "发送初值" 112.
        let rx = input "接收初值" 112.
        let counters = label ""
        let owner =
            meter.Options.Iec.Masters |> Array.tryPick (fun m -> if String.IsNullOrEmpty m.Owner then None else Some m.Owner)
            |> Option.defaultWith (fun () -> Guid.NewGuid().ToString("N"))
        block.PasswordChar <- '●'
        authKey.PasswordChar <- '●'
        let codes = [|0;1;2;6;5|]
        let modes = [|"免密";"LLS";"High (AES-128)";"HLS-SHA256";"HLS-GMAC"|]
        let mode = choice "登录认证" modes
        let password = input "测试密码" 150.
        password.PasswordChar <- '●'
        let mutable current = Access.guest
        let load item =
            let draft = defaultArg item Access.guest
            current <-
                meter.Options.Iec.Masters |> Array.tryFind (fun m -> {m with Registered=false}={draft with Registered=false})
                |> Option.defaultValue draft
            id.Text <- if item.IsNone then "" else string current.Client
            caller.Text <- current.Caller
            responder.Text <- current.Responder
            mode.SelectedIndex <- Array.findIndex ((=) current.Auth) codes
            password.Text <- ""
            suite.IsChecked <- Nullable current.Suite0
            block.Text <- ""
            authKey.Text <- ""
            tx.Text <- string current.FirstSend
            rx.Text <- string current.FirstReceive
            counters.Text <-
                if current.Registered && not (Access.missing current) then
                    try
                        let count sending =
                            let n = Counters.current current sending
                            if n<0L then "尚无记录" else string n
                        $"发送计数 {count true} · 接收计数 {count false}"
                    with _ -> "无法恢复计数，请更换安全配置。"
                else "首次使用时设置，已有计数不能调低。"
        let capture () =
            let client = number id 1 65535
            let auth = codes[mode.SelectedIndex]
            let secret =
                if auth=0 || auth=5 then ""
                elif not (String.IsNullOrEmpty password.Text) then
                    let raw = Text.Encoding.UTF8.GetBytes password.Text
                    if raw.Length>64 then invalidOp "请使用不超过 64 字节的测试密码。"
                    Access.protect raw
                elif current.Client=client && current.Auth=auth then current.Secret
                else ""
            let key (field:TextBox) existing =
                if auth<>5 && not (suite.IsChecked.GetValueOrDefault()) then ""
                elif String.IsNullOrEmpty field.Text then existing
                elif Access.validHex 16 field.Text then Access.protect (Convert.FromHexString field.Text)
                else invalidOp $"{field.PlaceholderText}需要 32 位十六进制数。"
            let counter (field:TextBox) =
                match UInt32.TryParse field.Text with
                | true,n -> n
                | _ -> invalidOp "计数初值为 0 至 4294967295。"
            let encryption = key block current.BlockKey
            let same = Access.unlock encryption=Access.unlock current.BlockKey && caller.Text=current.Caller && responder.Text=current.Responder
            let m =
                {Client=client;Auth=auth;Secret=secret;Caller=string caller.Text;Responder=string responder.Text
                 Suite0=suite.IsChecked.GetValueOrDefault();BlockKey=encryption;AuthKey=key authKey current.AuthKey;Owner=owner;Registered=same && current.Registered
                 FirstSend=counter tx;FirstReceive=counter rx}
            if auth=2 && (Access.unlock secret |> Option.map Array.length)<>Some 16 then invalidOp "High 需要 16 字节的测试密码。"
            if Access.missing m then
                if auth<>0 && auth<>5 && (Access.unlock secret).IsNone then invalidOp "请填写主站的测试密码。"
                invalidOp "请填写全局加密密钥和认证密钥，各 32 位十六进制数。"
            m
        let describe m =
            let hint = if Access.missing m then " · 缺少凭据" else ""
            $"{m.Client} · {modes[Array.findIndex ((=) m.Auth) codes]}{hint}"
        let passwordRow = field "测试密码" password
        let titles = stack [
            row [field "主站系统标题" caller;field "电表系统标题" responder]
            hint "两个系统标题各填 16 位十六进制数，且不能相同。"]
        let keys = stack [
            row [field "全局加密密钥（32 位十六进制）" block;field "认证密钥（32 位十六进制）" authKey]
            row [field "发送计数初值" tx;field "接收计数初值" rx;counters]]
        let guidance = hint ""
        let update () =
            let auth = codes[mode.SelectedIndex]
            passwordRow.IsVisible <- auth<>0 && auth<>5
            keys.IsVisible <- auth=5 || suite.IsChecked.GetValueOrDefault()
            titles.IsVisible <- keys.IsVisible || auth=6
            let credential =
                if auth=2 then "High 需要 16 字节的密码。"
                elif passwordRow.IsVisible then "密码最多 64 字节。"
                else ""
            guidance.IsVisible <- keys.IsVisible || passwordRow.IsVisible
            guidance.Text <- credential+"密码和密钥仅保存在本机。编辑原主站时可留空沿用，复制或导入后请重新填写。"
        mode.SelectionChanged.Add(fun _ -> update())
        suite.IsCheckedChanged.Add(fun _ -> update())
        editor meter.Running "主站" meter.Options.Iec.Masters describe
            [hint "主站地址和登录方式要与客户端一致。移除全部主站后，电表会拒绝所有 IEC 登录请求。"
             row [field "主站地址" id;field "登录方式" mode;passwordRow]
             suite;guidance;titles;keys]
            (fun item -> load item;update()) capture (fun others m -> Access.validateMasters (Array.append others [|m|])) report

    let methods (meter:Meter) report =
        let ln = input "方法目标 OBIS" 175.
        let operation = choice "执行的操作" [|"寄存器清零（Register 1）";"调整时钟（Clock 6）";"寄存器赋值（Register）";"数据赋值（Data）"|]
        let id = input "方法编号" 88.
        let name = input "方法名称" 148.
        let access = choice "ACTION 权限" levels
        let kind = choice "方法参数" Obis.parameters
        let value = input "固定值" 135.
        let fields,setTarget,target = binding meter
        let targets cls = Cosem.objects meter |> Array.filter (fun m -> m.Class=cls && m.Source<>"")
        let registers = objectPicker (targets 3) ln
        let data = objectPicker (targets 1) ln
        let source = row [field "目标 OBIS" ln;field "从已应用的目录选取" (stack [registers;data])]
        let constant = field "固定值" value
        let custom = stack [
            row [field "方法编号" id;field "方法名称" name;field "方法参数" kind;constant]
            field "写入哪个字段" fields]
        let help = hint ""
        let update () =
            source.IsVisible <- operation.SelectedIndex<>1
            data.IsVisible <- operation.SelectedIndex=3
            registers.IsVisible <- not data.IsVisible
            custom.IsVisible <- operation.SelectedIndex>=2
            constant.IsVisible <- kind.SelectedIndex=3
            help.Text <-
                match operation.SelectedIndex with
                | 0 -> "清零会把目标寄存器对应的标识字段改为 0。"
                | 1 -> $"主站发送调整秒数，电表时钟（{Obis.clock}）按该秒数前移或后移。"
                | _ -> "主站调用时，电表把收到的参数或指定的固定值写入所选字段。寄存器方法 1 只用于清零。"
        operation.SelectionChanged.Add(fun _ -> update())
        kind.SelectionChanged.Add(fun _ -> update())
        let load item =
            let op = defaultArg item (Obis.standard 3 "" 1)
            operation.SelectedIndex <- if op.Class=8 then 1 elif op.Class=1 then 3 elif op.Number=1 then 0 else 2
            ln.Text <- if op.Class=8 then "" else op.Ln
            id.Text <- if operation.SelectedIndex<2 then "2" else string op.Number
            name.Text <- if operation.SelectedIndex<2 then "" else op.Label
            access.SelectedIndex <- op.Minimum
            setTarget op.Source op.Field
            kind.SelectedIndex <- Array.tryFindIndex ((=) op.Parameter) Obis.parameters |> Option.defaultValue 0
            value.Text <- op.Constant
            update()
        let capture () =
            let standard c address n = {Obis.standard c address n with Minimum=access.SelectedIndex}
            match operation.SelectedIndex with
            | 1 -> standard 8 Obis.clock 6
            | _ when not (Obis.validLn ln.Text) -> invalidOp "请选择目标 OBIS，或输入 6 段用点分隔的数字，每段为 0 至 255。"
            | 0 -> standard 3 ln.Text 1
            | selected ->
                let cls = if selected=2 then 3 else 1
                let n = number id (if cls=3 then 2 else 1) 127
                let source,index,t = target()
                {standard cls ln.Text n with Label=name.Text;Source=source;Field=index;Kind=t
                                             Parameter=string kind.SelectedItem;Constant=if constant.IsVisible then value.Text else ""}
        editor meter.Running "方法" meter.Options.Iec.Methods (fun op -> $"{op.Ln} · {op.Number} {op.Label}")
            [row [field "执行的操作" operation;field "调用权限 ACTION" access];help;source;custom]
            load capture (fun others op -> Obis.validateMethods (Array.append others [|op|])) report
