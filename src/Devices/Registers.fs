namespace MyDebugTools.Devices.Modbus

open System
open System.Collections.Generic
open System.Text.Json
open Avalonia
open Avalonia.Threading
open MyDebugTools.Contracts

// The wire function codes for reading each area double as its stable identifier.
module Area =
    let names = [|"线圈"; "离散输入"; "保持寄存器"; "输入寄存器"|]
    let key area address = (area-1)*65536 + address
    let limit area = if area<=2 then 1 else 65535

[<CLIMutable>]
type RegisterDefinition = { Name:string; Format:int; Order:int }

module private Definitions =
    let at (defs:Dictionary<int,RegisterDefinition>) area address : Target =
        match defs.TryGetValue(Area.key area address) with
        | true,d -> {Area=area;Address=address;Format=d.Format;Order=d.Order}
        | _ -> {Area=area;Address=address;Format=0;Order=0}

    let resolve defs area address =
        if area<1 || area>4 || address<0 || address>65535 then invalidOp "寄存器地址越界"
        if area>2 && address>0 && RegisterValue.width (at defs area (address-1))=2 then at defs area (address-1)
        else at defs area address

    let validate defs =
        for KeyValue(key,d:RegisterDefinition) in defs do
            if key<0 || key>=262144 || isNull (box d) || isNull d.Name then invalidOp "寄存器定义无效"
            let t = at defs (key/65536+1) (key%65536)
            if not (RegisterValue.valid t) || (t.Area<=2 && t.Format<>0) ||
               (RegisterValue.width t=2 && defs.ContainsKey(key+1)) then
                invalidOp $"地址 {t.Address} 的寄存器定义重叠或越界"

    let migrate (monitor:Target) (editor:Target) =
        let defs = Dictionary<int,RegisterDefinition>()
        // The old two views could interpret the same words differently. Keep the monitored type first.
        let overlaps =
            editor.Area=monitor.Area && editor.Address<monitor.Address+RegisterValue.width monitor &&
            monitor.Address<editor.Address+RegisterValue.width editor
        for t in (if overlaps then [monitor] else [monitor;editor]) do
            if t.Area>2 && t.Format<>0 then
                defs[Area.key t.Area t.Address] <- {Name="";Format=t.Format;Order=t.Order}
        defs

[<CLIMutable>]
type Preferences = {
    Version:int
    Station:int
    Area:int
    Address:int
    Format:int
    Order:int
    Monitor:Target
    Seconds:int
    ChartHeight:float
    ChartFolded:bool
    Values:Dictionary<int,int>
    Definitions:Dictionary<int,RegisterDefinition>
}

type RowEdit = { Target:Target; Name:string option; Value:string option }

type private Change = { Key:int; Before:int }
type private Batch = { At:int64; Changes:Change[] }

/// Each device has a single register image and a bounded journal shared by all connections.
type Registers(settings:ProtocolSettings) =
    let gate = obj()
    let journal = Queue<Batch>()
    let mutable changeCount = 0
    let mutable revision = 0L
    let editing (p:Preferences) : Target = {Area=p.Area;Address=p.Address;Format=p.Format;Order=p.Order}
    let mutable since = Environment.TickCount64
    let mutable state =
        match settings.Read() with
        | "" ->
            { Version=2; Definitions=Dictionary(); ChartHeight=136.; ChartFolded=false; Station=1; Area=3; Address=0; Format=0; Order=0
              Monitor={Area=3;Address=0;Format=0;Order=0}; Seconds=60; Values=Dictionary() }
        | json ->
            let p = JsonSerializer.Deserialize<Preferences>(json)
            if isNull(box p) || (p.Version<>1 && p.Version<>2) || p.Station<1 || p.Station>247 ||
               not (RegisterValue.valid (editing p)) ||
               (not (isNull (box p.Monitor)) && not (RegisterValue.valid p.Monitor)) ||
               not (List.contains p.Seconds [30;60;300]) ||
               isNull p.Values || p.Values |> Seq.exists (fun pair ->
                   pair.Key<0 || pair.Key>=262144 || pair.Value<0 || pair.Value>Area.limit (pair.Key/65536+1)) then
                invalidOp "Modbus 设置版本或数值无效，请检查导入文件"
            let watch = if isNull (box p.Monitor) then editing p else p.Monitor
            let defs = if p.Version=1 then Definitions.migrate watch (editing p) else p.Definitions
            if isNull defs then invalidOp "缺少寄存器定义"
            Definitions.validate defs
            let t = Definitions.resolve defs p.Area p.Address
            {p with Version=2;Definitions=defs;Address=t.Address;Format=t.Format;Order=t.Order
                    Monitor=Definitions.resolve defs watch.Area watch.Address}
    let resolve area address = Definitions.resolve state.Definitions area address
    let nameAt area address =
        match state.Definitions.TryGetValue(Area.key area address) with
        | true,d -> d.Name
        | _ -> ""
    let focus (t:Target) =
        let watch = resolve state.Monitor.Area state.Monitor.Address
        state <- {state with Area=t.Area;Address=t.Address;Format=t.Format;Order=t.Order;Monitor=watch}
    let mutable error = ""
    let mutable pending = false
    let value key = state.Values.GetValueOrDefault key
    let write area address (values:int[]) =
        let now = Environment.TickCount64
        let changes = ResizeArray<Change>()
        for i = 0 to values.Length-1 do
            let key = Area.key area (address+i)
            let before,after = value key,values[i]
            if after<>before then
                if after=0 then state.Values.Remove key |> ignore
                else state.Values[key] <- after
                changes.Add {Key=key;Before=before}
        if changes.Count>0 then
            revision <- revision+1L
            journal.Enqueue {At=now;Changes=changes.ToArray()}
            changeCount <- changeCount+changes.Count
            while changeCount>8192 || (journal.Count>0 && journal.Peek().At < now-300000L) do
                let batch = journal.Dequeue()
                since <- batch.At
                changeCount <- changeCount-batch.Changes.Length
        changes.Count>0

    let save () =
        if pending then
            pending <- false
            try
                settings.Save(JsonSerializer.Serialize state)
                error <- ""
            with e ->
                error <- "Modbus 设置保存失败 · " + e.Message
    let changed () =
        // Device settings are owned by the desktop. Merge writes pending on its dispatcher.
        let queued = pending
        pending <- true
        if isNull Application.Current || Dispatcher.UIThread.CheckAccess() then save()
        elif not queued then Dispatcher.UIThread.Post(fun () -> lock gate save)

    member _.Flush() = lock gate save
    member _.Error = lock gate (fun () -> error)
    member _.Station = lock gate (fun () -> state.Station)
    member _.Editing = lock gate (fun () -> editing state)
    member _.Monitor = lock gate (fun () -> state.Monitor)
    member _.Chart = lock gate (fun () -> max 136. state.ChartHeight,state.ChartFolded)
    member _.SaveChart(height,folded) =
        lock gate (fun () ->
            state <- {state with ChartHeight=height;ChartFolded=folded}
            changed())
    member _.Seconds = lock gate (fun () -> state.Seconds)
    member _.SetStation n =
        if n<1 || n>247 then invalidArg "station" "站号须在 1 到 247 之间"
        lock gate (fun () ->
            state <- {state with Station=n}
            changed())
    member _.Resolve(area,address) = lock gate (fun () -> resolve area address)
    member _.Name(t:Target) = lock gate (fun () -> nameAt t.Area t.Address)
    member _.Select(area,address) =
        lock gate (fun () ->
            focus (resolve area address)
            changed())
    member _.Revision = lock gate (fun () -> revision)
    member _.Query(area,filter,search:string) =
        let query = (string search).Trim()
        lock gate (fun () ->
            let rows = ResizeArray<int>()
            let mutable address = 0
            while address<65536 do
                let key = Area.key area address
                let found,d = state.Definitions.TryGetValue key
                let wide = found && area>2 && d.Format>=3
                let matches =
                    match filter with
                    | 1 -> found
                    | 2 when wide ->
                        let t = Definitions.at state.Definitions area address
                        RegisterValue.decode t [|value key;value (key+1)|] 0 <> 0.
                    | 2 -> value key<>0
                    | _ -> true
                if matches && (query="" || (found && d.Name.Contains(query,StringComparison.OrdinalIgnoreCase))) then
                    rows.Add address
                address <- address + (if wide then 2 else 1)
            rows.ToArray())
    member _.Reading(t:Target) =
        lock gate (fun () ->
            let key = Area.key t.Area t.Address
            let words = Array.init (RegisterValue.width t) (fun i -> value (key+i))
            RegisterValue.decode t words 0 |> RegisterValue.display t)

    /// Parse the entire selection and check word ownership before a single mutation.
    member _.Apply(edits:RowEdit[]) =
        if edits.Length=0 then invalidOp "请选择寄存器"
        lock gate (fun () ->
            let defs = state.Definitions
            let occupied = HashSet<int>()
            let plan = edits |> Array.map (fun edit ->
                let t = edit.Target
                if not (RegisterValue.valid t) then invalidOp $"地址 {t.Address} 越界，32 位数值需要两个连续地址"
                if t.Area<=2 && t.Format<>0 then invalidOp "线圈和离散输入只能使用位值"
                let owner = resolve t.Area t.Address
                if owner.Address<>t.Address then invalidOp $"地址 {t.Address} 已由地址 {owner.Address} 的 32 位定义占用"
                let key = Area.key t.Area t.Address
                let step = RegisterValue.width t
                if step=2 && defs.ContainsKey(key+1) then
                    invalidOp $"地址 {t.Address+1} 已有定义，请先恢复该地址的默认定义"
                for i in 0..step-1 do
                    if not (occupied.Add(key+i)) then invalidOp $"地址 {t.Address+i} 在所选项目中重叠"
                let label = defaultArg edit.Name (nameAt t.Area t.Address)
                if label.IndexOfAny([|'\t';'\n';'\r'|])>=0 then invalidOp "名称不能包含制表符或换行"
                let words =
                    match edit.Value with
                    | None -> [||]
                    | Some text ->
                        try RegisterValue.parse t text
                        with ex -> invalidOp $"地址 {t.Address} · {ex.Message}"
                let define = edit.Name.IsSome || t<>owner
                key,t,define,label.Trim(),words)
            for key,t,define,name,words in plan do
                if define then
                    defs[key] <- {Name=name;Format=t.Format;Order=if RegisterValue.width t=2 then t.Order else 0}
                if words.Length>0 then write t.Area t.Address words |> ignore
            let first = edits[0].Target
            focus (resolve first.Area first.Address)
            changed())

    member this.Define(t:Target,name:string,count:int,initial:string) =
        let step = RegisterValue.width t
        if not (RegisterValue.valid t) || count<1 || count>(65536-t.Address)/step then
            invalidOp "定义超出地址范围，32 位数值需要两个连续地址"
        let prefix = (string name).Trim()
        let value = if String.IsNullOrWhiteSpace initial then None else Some initial
        Array.init count (fun i ->
            let item = {t with Address=t.Address+i*step}
            let label =
                if count=1 then prefix
                elif prefix="" then this.Name item
                else $"{prefix} {i+1}"
            {Target=item;Name=Some label;Value=value}) |> this.Apply

    member _.Reset(items:Target[]) =
        lock gate (fun () ->
            for t in items do state.Definitions.Remove(Area.key t.Area t.Address) |> ignore
            focus (resolve state.Area state.Address)
            changed())
    member this.ResetDefinition() = this.Reset [|this.Editing|]
    member _.Watch() =
        lock gate (fun () ->
            state <- {state with Monitor=editing state}
            changed())
    member _.SetSeconds seconds =
        if not (List.contains seconds [30;60;300]) then invalidArg "seconds" "曲线时长无效"
        lock gate (fun () ->
            state <- {state with Seconds=seconds}
            changed())
    member _.Read(area,address,count) =
        lock gate (fun () -> Array.init count (fun i -> value (Area.key area (address+i))))
    member _.Write(area,address,values:int[]) =
        if area<1 || area>4 || address<0 || address>65535 || values.Length > 65536-address ||
           values |> Array.exists (fun n -> n<0 || n>Area.limit area) then
            invalidArg "values" "地址或数值超出范围"
        lock gate (fun () ->
            if write area address values then changed())

    member _.Trace() =
        lock gate (fun () ->
            let t = state.Monitor
            let now = Environment.TickCount64
            let first = max since (now - int64 state.Seconds*1000L)
            let key = Area.key t.Area t.Address
            let words = Array.init (RegisterValue.width t) (fun i -> value (key+i))
            let points = ResizeArray<int64*float>()
            let mutable reading = RegisterValue.decode t words 0
            points.Add(now,reading)
            // Undo complete writes in reverse so a two-word write never produces a torn sample.
            let batches = journal.ToArray()
            for i = batches.Length-1 downto 0 do
                let batch = batches[i]
                if batch.At>=first then
                    let mutable touched = false
                    for change in batch.Changes do
                        let offset = change.Key-key
                        if offset>=0 && offset<words.Length then
                            words[offset] <- change.Before
                            touched <- true
                    if touched then
                        points.Add(batch.At,reading)
                        reading <- RegisterValue.decode t words 0
            points.Add(first,reading)
            points.Reverse()
            points.ToArray())
