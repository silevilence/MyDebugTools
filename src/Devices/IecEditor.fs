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

    let levels = [|"禁止";"免密及以上";"LLS 及以上";"仅 HLS"|]
    let permissions (meter:Meter) report =
        let ln = input "权限目标 OBIS" 165.
        let attr = input "属性编号" 80.
        let write = choice "SET 权限" levels
        let access = choice "GET 权限" levels
        let load item =
            let r = defaultArg item {Ln="";Attribute=2;Read=1;Write=0}
            ln.Text <- r.Ln
            attr.Text <- string r.Attribute
            write.SelectedIndex <- r.Write
            access.SelectedIndex <- r.Read
        let capture () = {Ln=ln.Text;Attribute=number attr 1 3;Read=access.SelectedIndex;Write=write.SelectedIndex}
        editor "属性权限" meter.Options.Iec.Rules (fun r -> $"{r.Ln} · 属性 {r.Attribute}")
            [row [ln;attr;label "GET";access;label "SET";write];label "1 逻辑名 · 2 值或目录 · 3 倍率单位。权限只约束 IEC，645 可单独关闭。"]
            load capture (fun others r -> Obis.validateRules (Array.append others [|r|])) report

    let masters (meter:Meter) report =
        let id = input "主站地址" 83.
        let caller = input "主站系统标题" 185.
        let responder = input "电表系统标题" 185.
        let suite = CheckBox(Content="Suite 0 · 加密并校验业务报文")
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
            id.Text <- string current.Client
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
                    try $"已发至 {Counters.current current true} · 已收至 {Counters.current current false}"
                    with _ -> "无法恢复计数，请更换安全配置。"
                else "初次使用时设定收发计数，不能回退。"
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
                else invalidOp "密钥应为 32 位十六进制。"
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
            if Access.missing m then invalidOp "请补填测试凭据。"
            m
        let describe m =
            let hint = if Access.missing m then " · 缺少凭据" else ""
            $"{m.Client} · {modes[Array.findIndex ((=) m.Auth) codes]}{hint}"
        editor "主站" meter.Options.Iec.Masters describe
            [row [id;mode;password;suite];row [caller;responder];row [block;authKey]
             row [label "发送初值";tx;label "接收初值";rx;counters]
             label "GMAC 或 Suite 0 的密钥各 32 位十六进制，系统标题各 16 位。"
             label "High 用 16 字节密码，SHA256 还需填写两个系统标题（各 16 位十六进制）。";label "编辑时留空保留原密码。密码仅在本机保存，复制或迁移后请补填。"]
            load capture (fun others m -> Access.validateMasters (Array.append others [|m|])) report

    let methods (meter:Meter) report =
        let ln = input "方法目标 OBIS" 165.
        let cls = choice "方法对象类" [|"Register";"Data";"Clock"|]
        let id = input "方法编号" 73.
        let name = input "方法名称" 120.
        let access = choice "ACTION 权限" levels
        let kind = choice "方法参数" Obis.parameters
        let value = input "固定值" 115.
        let fields,setTarget,target = binding meter
        let load item =
            let op = defaultArg item (Obis.standard 3 "" 1)
            ln.Text <- op.Ln
            cls.SelectedIndex <- if op.Class=3 then 0 elif op.Class=8 then 2 else 1
            id.Text <- string op.Number
            name.Text <- op.Label
            access.SelectedIndex <- op.Minimum
            setTarget op.Source op.Field
            kind.SelectedIndex <- Array.tryFindIndex ((=) op.Parameter) Obis.parameters |> Option.defaultValue 0
            value.Text <- op.Constant
        let capture () =
            let n = number id 1 127
            let c = [|3;1;8|][cls.SelectedIndex]
            let op = {Obis.standard c ln.Text n with Minimum=access.SelectedIndex}
            if c=8 then op
            elif c=3 && n=1 then
                if name.Text<>"清零" then invalidOp "Register 方法 1 保留为清零。"
                op
            else
                let source,index,t = target()
                {op with Label=name.Text;Source=source;Field=index;Kind=t;Parameter=string kind.SelectedItem;Constant=value.Text}
        editor "方法权限与赋值" meter.Options.Iec.Methods (fun op -> $"{op.Ln} · {op.Number} {op.Label}")
            [row [cls;ln;id;name;label "ACTION";access]
             label "Register 方法 1 清零，Clock 方法 6 移时。自定义方法需另选编号，填写下方赋值目标和参数。"
             fields;row [kind;value]]
            load capture (fun others op -> Obis.validateMethods (Array.append others [|op|])) report
