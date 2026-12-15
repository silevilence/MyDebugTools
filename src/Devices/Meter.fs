namespace MyDebugTools.Devices.Meter

open System
open System.Collections.Generic
open System.Text.Json
open Avalonia
open Avalonia.Threading
open MyDebugTools.Contracts
open MyDebugTools.Devices

[<CLIMutable>]
type IecSettings = { Port:int; Address:int; Mappings:Mapping[]; Masters:Master[]; Rules:Permission[]; Methods:Operation[] }

[<CLIMutable>]
type MeterOptions = {
    ClockEpoch:int64
    Iec:IecSettings
    Address:string
    LittleEndian:bool
    AllowFE:bool
    RequirePassword:bool
    Password:string
    Enabled:string[]
}

[<CLIMutable>]
type ValueTable = { Version:int; Rows:Reading[] }

[<CLIMutable>]
type MeterFile = { Version:int; Options:MeterOptions; Rows:Reading[]; Watch:string; Field:int; Seconds:int }

module MeterConfig =
    let defaults =
        {ClockEpoch=0L;Address="000000000001";LittleEndian=true;AllowFE=true;RequirePassword=false
         Iec={Port=1;Address=1;Mappings=[||];Masters=[|Access.guest|];Rules=[||];Methods=[||]};Password="00000000";Enabled=[|"dlt645.2007"|]}

    let validate (o:MeterOptions) =
        if isNull(box o) then invalidOp "文件中缺少电表设置。"
        if String.IsNullOrEmpty o.Address || o.Address.Length>12 || not (Seq.forall Char.IsAsciiDigit o.Address) then
            invalidOp "请输入 1 至 12 位数字作为表号。"
        if o.Address="999999999999" then invalidOp "999999999999 是广播地址，请换一个表号。"
        if isNull o.Password || o.Password.Length<>8 || not (Seq.forall Char.IsAsciiHexDigit o.Password) then
            invalidOp "请输入 8 位十六进制数，前 2 位是权限，后 6 位是密码。例如 02000000。"
        if isNull o.Enabled || o.Enabled.Length=0 || Array.exists String.IsNullOrWhiteSpace o.Enabled then
            invalidOp "请至少选择一种通信协议。"
        if isNull(box o.Iec) && o.Enabled |> Array.exists (fun id -> id="iec46" || id="iec47") then
            invalidOp "缺少 IEC 设置，请检查配置文件。"
        if o.ClockEpoch<0L || o.ClockEpoch>DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() then invalidOp "走时基准无效。"
        let iec = if isNull(box o.Iec) then defaults.Iec else o.Iec
        if isNull iec.Masters || isNull iec.Mappings || isNull iec.Rules || isNull iec.Methods then
            invalidOp "IEC 设置不完整，请检查主站、映射与权限。"
        Access.validateMasters iec.Masters
        Obis.validateMethods iec.Methods
        Obis.validateRules iec.Rules
        Obis.validate iec.Mappings
        if iec.Address<1 || iec.Address>0xFFFFFFF then invalidOp "HDLC 服务端地址应为 1 至 268435455。"
        if iec.Port<1 || iec.Port>65535 then invalidOp "Wrapper 服务端口应为 1 至 65535。"
        {o with Iec=iec;Address=o.Address.PadLeft(12,'0');Password=o.Password.ToUpperInvariant();Enabled=Array.distinct o.Enabled}

    let rows (items:Reading[]) =
        if isNull items then invalidOp "文件中没有标识表。"
        let map = Dictionary<string,Reading>()
        for i in 0..items.Length-1 do
            try
                let r = Values.normalize items[i]
                if not (map.TryAdd(r.Id,r)) then invalidOp $"标识 {r.Id} 重复了，请只保留一项。"
            with :? InvalidOperationException as e -> invalidOp $"请检查标识表第 {i+1} 项。{e.Message}"
        map

    let load (json:string) =
        if json="" then {Version=1;Options=defaults;Rows=[||];Watch="";Field=0;Seconds=60}
        else
            let file =
                try JsonSerializer.Deserialize<MeterFile> json
                with :? JsonException -> invalidOp "无法读取电表设置，请检查设置文件的 JSON 格式。"
            if isNull(box file) || file.Version<>1 then invalidOp "目前只支持版本 1 的电表设置。"
            if not (List.contains file.Seconds [30;60;300]) then invalidOp "曲线时长只能设为 30、60 或 300 秒。"
            {file with Options=validate file.Options}

    let portable (data:Settings) =
        let key = "Settings:devices.meter"
        let json = Config.get data key
        if json<>"" then
            let file = load json
            let table = rows file.Rows
            if file.Options.ClockEpoch<>0L then
                match MeterClock.parse (fun id -> match table.TryGetValue id with true,r -> Some r | _ -> None) with
                | Error msg -> invalidOp msg
                | Ok _ -> ()
            let iec = file.Options.Iec
            let clean = {iec with Masters=Array.map Access.withoutSecrets iec.Masters}
            data[key] <- JsonSerializer.Serialize {file with Options={file.Options with Iec=clean}}
        data

    let parseTable (json:string) =
        let table =
            try JsonSerializer.Deserialize<ValueTable> json
            with :? JsonException as e ->
                let location = if e.LineNumber.HasValue then $"第 {e.LineNumber.Value+1L} 行的" else ""
                invalidOp $"请检查文件{location} JSON 格式，或选择用“导出标识表”保存的文件。"
        if isNull(box table) || table.Version<>1 then invalidOp "请选择版本 1 的标识表文件。"
        rows table.Rows

type Meter(settings:ProtocolSettings,?now:unit -> int64) =
    let milliseconds = defaultArg now (fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    let gate = obj()
    let initial = MeterConfig.load (settings.Read())
    let mutable rows = MeterConfig.rows initial.Rows
    let mutable options = initial.Options
    let mutable watch,field,seconds = initial.Watch,initial.Field,initial.Seconds
    let mutable revision = 0L
    let mutable diagnostic = ""
    let mutable error = ""
    let mutable pending = false
    let history = Queue<int64*string*Reading option>()
    let mutable since = Environment.TickCount64
    let validateWatch () =
        if isNull watch || not (rows.ContainsKey watch) then watch <- ""
        if watch="" || field<0 || field>=rows[watch].Types.Length then field <- 0
    do validateWatch()
    let save () =
        if pending then
            pending <- false
            try
                let file = {Version=1;Options=options;Rows=Seq.toArray rows.Values;Watch=watch;Field=field;Seconds=seconds}
                settings.Save(JsonSerializer.Serialize file)
                error <- ""
            with e -> error <- "无法保存电表设置和标识表。" + e.Message
    let changed () =
        let queued = pending
        pending <- true
        if isNull Application.Current || Dispatcher.UIThread.CheckAccess() then save()
        elif not queued then Dispatcher.UIThread.Post(fun () -> lock gate save)
    let stored id =
        match rows.TryGetValue id with
        | true,r -> Some r
        | _ -> None
    let running () = options.ClockEpoch<>0L
    let clock () =
        MeterClock.parse stored |> Result.bind (fun dt ->
            let elapsed = if running() then max 0L ((milliseconds()-options.ClockEpoch)/1000L) else 0L
            if elapsed>=int64 (DateTime(2100,1,1)-dt).TotalSeconds then Error "电表时钟超出 2000 至 2099 年。"
            else Ok (dt.AddSeconds(float elapsed)))
    let find id =
        match stored id with
        | Some r when running() && MeterClock.isPart id ->
            match clock() with
            | Ok dt -> Some(MeterClock.update dt r)
            | Error msg -> error <- msg;None
        | other -> other
    let update (r:Reading) =
        let old = stored r.Id
        if old<>Some r then
            let now = Environment.TickCount64
            history.Enqueue(now,r.Id,old)
            while history.Count>8192 || (let t,_,_ = history.Peek() in t<now-300000L) do
                let t,_,_ = history.Dequeue()
                since <- t
            rows[r.Id] <- r
            validateWatch()
            revision <- revision+1L
    let calibrate (dt:DateTime) ticking (replacement:Reading option) =
        if dt.Year<2000 || dt.Year>2099 then invalidOp "日期范围为 2000 至 2099 年。"
        let part id =
            match replacement with
            | Some r when r.Id=id -> MeterClock.update dt r
            | _ -> MeterClock.update dt rows[id]
        let d,t = part MeterClock.date,part MeterClock.time
        update d
        update t
        options <- {options with ClockEpoch=if ticking then milliseconds() else 0L}
        revision <- revision+1L
        changed()
    let put (r:Reading) =
        if running() && MeterClock.isPart r.Id then
            match MeterClock.parse (fun id -> if id=r.Id then Some r else find id) with
            | Error msg -> invalidOp msg
            | Ok dt ->
                calibrate dt true (Some r)
        elif stored r.Id<>Some r then
            update r
            changed()
    let snapshot () = rows.Keys |> Seq.choose find |> Seq.toArray
    let write little id (bytes:byte[]) =
        lock gate (fun () ->
            try
                let key = Values.identifier id
                if isNull bytes || bytes.Length<1 || bytes.Length>188 then invalidOp "每个标识可写入 1 至 188 字节。"
                let row =
                    match find key |> Option.orElseWith (fun () -> Values.standard key) with
                    | Some r -> r
                    | None -> {Id=key;Name=key;Types=[| $"Hex{bytes.Length}" |];Values=[||]}
                let values = Values.decode little row.Types bytes
                put {row with Values=values}
                Ok ()
            with e -> Error e.Message)

    member _.Context =
        lock gate (fun () ->
            let little = options.LittleEndian
            {Address=options.Address;LittleEndian=little;AllowFE=options.AllowFE
             WritePassword=if options.RequirePassword then Some options.Password else None
             ReadValue=fun id -> lock gate (fun () -> find (Values.identifier id) |> Option.map (Values.encode little))
             WriteValue=write little})
    member _.Clock = lock gate clock
    member _.Calibrate dt = lock gate (fun () -> calibrate dt (running()) None)
    member _.Running = settings.Running()
    member _.Flush() = lock gate save
    member _.Diagnostic with get() = lock gate (fun () -> diagnostic) and set value = lock gate (fun () -> diagnostic <- value)
    member _.Error = lock gate (fun () -> error)
    member _.Revision = lock gate (fun () -> revision + (if running() then (milliseconds()-options.ClockEpoch)/1000L else 0L))
    member _.Options = lock gate (fun () -> options)
    member _.Configure value =
        lock gate (fun () ->
            if settings.Running() then invalidOp "请先关闭设备再修改电表设置"
            let valid = MeterConfig.validate value
            let ticking = valid.ClockEpoch<>0L
            let change =
                if ticking=running() then None
                else
                    match clock() with
                    | Error msg when ticking -> invalidOp msg
                    | Error _ -> None
                    | Ok dt -> Some dt
            let next = {valid with Iec={valid.Iec with Masters=Array.map Counters.initialize valid.Iec.Masters}}
            change |> Option.iter (fun dt -> calibrate dt ticking None)
            if not ticking then options <- {options with ClockEpoch=0L}
            options <- {next with ClockEpoch=options.ClockEpoch}
            revision <- revision+1L
            changed())
    member _.Rows = lock gate (fun () -> snapshot() |> Seq.sortBy _.Id |> Seq.toArray)
    member _.Find id = lock gate (fun () -> find id)
    member internal _.WithLock f = lock gate f
    member _.Set row = lock gate (fun () -> put (Values.normalize row))
    member _.Remove id =
        lock gate (fun () ->
            if running() && MeterClock.isPart id then invalidOp "请先在“电表设置”中取消勾选“自动走时”，再删除日期或时间。"
            if rows.Remove id then
                validateWatch()
                revision <- revision+1L
                changed())
    member _.Export() =
        lock gate (fun () ->
            JsonSerializer.Serialize({Version=1;Rows=snapshot()},JsonSerializerOptions(WriteIndented=true,Encoder=Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)))
    member _.Import json =
        let replacement = MeterConfig.parseTable json
        lock gate (fun () ->
            if running() then
                match MeterClock.parse (fun id -> match replacement.TryGetValue id with true,r -> Some r | _ -> None) with
                | Error message -> invalidOp message
                | Ok _ -> options <- {options with ClockEpoch=milliseconds()}
            rows <- replacement
            validateWatch()
            history.Clear()
            since <- Environment.TickCount64
            revision <- revision+1L
            changed())
    member _.Watch(id,index) =
        lock gate (fun () ->
            if not (rows.ContainsKey id) || index<0 || index>=rows[id].Types.Length then invalidOp "找不到这个字段，请重新选择要查看的曲线。"
            watch <- id
            field <- index
            changed())
    member _.Seconds
        with get() = lock gate (fun () -> seconds)
        and set value =
            if not (List.contains value [30;60;300]) then invalidOp "请选择 30 秒、1 分钟或 5 分钟。"
            lock gate (fun () -> seconds <- value;changed())
    member _.Trace() =
        lock gate (fun () ->
            find watch |> Option.map (fun row ->
                let points = ResizeArray<int64*float>()
                match Values.numeric row field with
                | None -> ()
                | Some current ->
                    let now = Environment.TickCount64
                    let mutable start = max since (now-int64 seconds*1000L)
                    let mutable value = current
                    points.Add(now,value)
                    let changes = history.ToArray()
                    let mutable i = changes.Length-1
                    while i>=0 do
                        let time,key,before = changes[i]
                        if time<start then i <- -1
                        elif key=watch then
                            match before with
                            | Some r when r.Types=row.Types ->
                                let previous = (Values.numeric r field).Value
                                if previous<>value then points.Add(time,value)
                                value <- previous
                            | _ ->
                                start <- time
                                i <- -1
                        i <- i-1
                    points.Add(start,value)
                    points.Reverse()
                row,field,points.ToArray()))
