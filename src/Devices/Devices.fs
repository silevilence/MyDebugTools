namespace MyDebugTools.Devices

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.IO.Ports
open System.Net.Sockets
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open MyDebugTools.Contracts

type Device(data: Settings, save: unit -> unit, check: Binding -> unit, available: unit -> SimulationProtocol array, owner: string -> string option) =
    let mutable binding = None
    let get = Config.get data
    let logs = Queue<Entry>()
    let mutable generation = 0L
    let mutable dropped = 0
    let mutable sent = 0L
    let mutable received = 0L
    let mutable state = "已关闭"
    let mutable active: CancellationTokenSource option = None
    let mutable channel: DeviceChannel option = None
    let mutable worker = Task.CompletedTask
    let mutable closing = Task.CompletedTask
    let log kind peer bytes =
        lock logs (fun () ->
            if kind = "发送" then sent <- sent + 1L
            if kind = "接收" then received <- received + 1L
            logs.Enqueue {Time=DateTimeOffset.Now;Kind=kind;Peer=peer;Bytes=bytes}
            generation <- generation + 1L
            if logs.Count > 2000 then
                logs.Dequeue() |> ignore
                dropped <- dropped + 1)
    let reserve resource =
        check resource
        binding <- Some resource
    let serial () =
        let name = get "Port"
        check (Serial name)
        if not (SerialPort.GetPortNames() |> Array.exists (fun s -> String.Equals(s,name,StringComparison.OrdinalIgnoreCase))) then
            invalidOp $"串口 {name} 不存在，请刷新后选择"
        let gap = Config.number "空闲间隔（毫秒）" 1 Int32.MaxValue (get "Gap")
        let speed = Config.number "波特率" 1 Int32.MaxValue (get "Baud")
        let bits = Config.number "数据位" 5 8 (get "Bits")
        let port = new SerialPort(name,speed,Enum.Parse<Parity>(get "Parity"),bits,Enum.Parse<StopBits>(get "Stop"),
                                  Handshake=Enum.Parse<Handshake>(get "Flow"), DtrEnable=(get "DTR"="开"))
        try
            if not ((get "Flow").Contains "RequestToSend") then port.RtsEnable <- get "RTS"="开"
            port.Open()
        with _ ->
            port.Dispose()
            reraise()
        binding <- Some(Serial name)
        state <- "接收中"
        port :> IDisposable, fun (session: Session) -> task {
            let token = session.Channel.Cancellation
            let route = {
                Peer={Key=name;Address=name}
                Write=fun bytes -> port.BaseStream.WriteAsync(bytes,0,bytes.Length,token)
            }
            session.Add route
            let buffer = Array.zeroCreate<byte> 8192
            use frame = new MemoryStream()
            let idle = Diagnostics.Stopwatch()
            while not token.IsCancellationRequested do
                if frame.Length>0L && idle.ElapsedMilliseconds >= int64 gap then
                    let bytes = frame.ToArray()
                    frame.SetLength 0L
                    do! session.Receive(route,bytes)
                let count = min buffer.Length port.BytesToRead
                if count>0 then
                    let read = port.Read(buffer,0,count)
                    frame.Write(buffer,0,read)
                    idle.Restart()
                else
                    token.WaitHandle.WaitOne(min 5 gap) |> ignore
        }
    let udp () =
        let target = Config.udpTarget get
        let ep = Config.endpoint "本地" (get "UdpAddress") (get "UdpPort")
        check (Network("UDP",ep))
        binding <- Some(Network("UDP",ep))
        let socket = new UdpClient(ep.AddressFamily, ExclusiveAddressUse=true)
        try socket.Client.Bind ep
        with _ ->
            socket.Dispose()
            reraise()
        state <- "接收中"
        socket :> IDisposable, fun (session:Session) -> task {
            let client = socket
            let token = session.Channel.Cancellation
            let route (address:IPEndPoint) = {
                Peer={Key=string address;Address=string address}
                Write=fun bytes -> task {
                    let! _ = client.SendAsync(ReadOnlyMemory bytes,address,token)
                    return ()
                }
            }
            target |> Option.iter (route >> session.Add)
            while not token.IsCancellationRequested do
                let! packet = client.ReceiveAsync token
                do! session.Receive(route packet.RemoteEndPoint,packet.Buffer)
        }

    let mutable cached: (SimulationProtocol * ProtocolInstance) option = None
    let release () =
        let previous = cached
        cached <- None
        previous |> Option.iter (fun (_,p) -> p.Dispose())
    let definition id =
        let source = get ("Owner:"+id)
        available() |> Array.tryFind (fun p -> p.Id=id && (source="" || owner id=Some source))
    let resolve () =
        let id = get "Protocol"
        if id="" then ProtocolInstance.create (fun _ -> Task.CompletedTask)
        else
            match cached with
            | Some(_,instance) -> instance
            | None ->
                match definition id with
                | None -> invalidOp $"协议 {id} 不可用，请在插件管理检查版本或改选仅接收"
                | Some p ->
                    let key = "Settings:"+id
                    let instance = p.Create {
                        Read=fun () -> get key
                        Save=fun value ->
                            let old = get key
                            data[key] <- value
                            try save()
                            with _ ->
                                data[key] <- old
                                reraise()
                        Running=fun () -> active.IsSome
                    }
                    cached <- Some(p,instance)
                    instance

    member _.Definition = definition (get "Protocol")
    member _.Panel() = (resolve()).Panel()
    member _.Release() = release()
    member _.RefreshProtocol() =
        match cached with
        | Some(p,_) when not (available() |> Array.exists (fun other -> obj.ReferenceEquals(p,other))) ->
            release()
        | _ -> ()
    member internal _.Data = data
    member internal _.Binding = if active.IsSome then binding else None
    member _.Peers = channel |> Option.map (fun c -> c.Peers()) |> Option.defaultValue [||]
    member _.Summary =
        match get "Mode" with
        | "TCP Server" -> "监听 " + get "ListenIP" + ":" + get "ListenPort"
        | "TCP Client" -> "连接 " + get "Host" + ":" + get "RemotePort"
        | "串口" ->
            let port = get "Port"
            let name = if String.IsNullOrWhiteSpace port then "未选择串口" else port
            name + " · " + get "Baud" + " 波特"
        | _ -> get "Mode" + " " + get "UdpAddress" + ":" + get "UdpPort"
    member _.Get key = get key
    member _.Set(key,value) =
        if active.IsSome then invalidOp "请先关闭设备"
        if key="Protocol" && get key<>value then
            release()
            owner value |> Option.iter (fun name -> data["Owner:"+value] <- name)
        data[key] <- value
        save()
    member _.Name = get "Name"
    member _.Id = get "Id"
    member _.Sent = lock logs (fun () -> sent)
    member _.Received = lock logs (fun () -> received)
    member _.Logs = lock logs logs.ToArray
    member _.LogVersion = lock logs (fun () -> generation,dropped)
    member _.ClearLog() =
        lock logs (fun () ->
            logs.Clear()
            dropped <- 0
            generation <- generation + 1L)
    member this.ExportLog() = this.Logs |> Array.map _.Format(false) |> String.concat Environment.NewLine
    member _.Running = active.IsSome
    member _.State = state
    member _.Open() =
        if active.IsSome then invalidOp "设备已开启"
        try
            if String.IsNullOrWhiteSpace(get "Name") then invalidOp "请填写设备名称"
            Config.validate get
            let instance = resolve()
            binding <- None
            let resource,run =
                match get "Mode" with
                | "TCP Server" -> Tcp.server get reserve (fun s -> state <- s) log
                | "TCP Client" -> Tcp.client get reserve (fun s -> state <- s) log
                | "串口" -> serial()
                | "UDP" -> udp()
                | _ -> invalidOp "通信方式不可用"
            let stop = new CancellationTokenSource()
            active <- Some stop
            worker <- Task.Run(Func<Task>(fun () -> task {
                let session = Session(get "Id",get "Mode",instance,stop.Token,log)
                try
                    use _resource = resource
                    channel <- Some session.Channel
                    instance.Start session.Channel
                    do! run session
                with e ->
                    if not stop.IsCancellationRequested then
                        state <- "通信失败 · " + e.Message
                        log "错误" state [||]
                channel <- None
                let failed = not stop.IsCancellationRequested
                stop.Cancel()
                try do! instance.Stop()
                with e ->
                    state <- "停止协议失败 · "+e.Message
                    log "错误" state [||]
                    return raise e
                if failed then
                    active <- None
                    stop.Dispose()
            }))
        with e ->
            state <- "开启失败 · " + e.Message
            log "错误" state [||]
            reraise()

    member _.Close() =
        if closing.IsCompleted then
            closing <- task {
                match active with
                | None -> ()
                | Some stop ->
                    state <- "关闭中"
                    try
                        if worker.IsFaulted then
                            let instance = resolve()
                            worker <- Task.Run(Func<Task>(instance.Stop))
                        else stop.Cancel()
                        do! worker
                        worker <- Task.CompletedTask
                        active <- None
                        stop.Dispose()
                        state <- "已关闭"
                    with e ->
                        state <- "关闭失败，可重试 · "+e.Message
                        return raise e
            }
        closing

[<CLIMutable>]
type DeviceFile = { Version:int; Devices:Settings array }

type ImportItem = { Name:string; Description:string; Data:Settings; Valid:bool }

type Fleet(path: string, ?protocols:unit -> SimulationProtocol array, ?owner:string -> string option) =
    let available = defaultArg protocols (fun () -> Array.copy Builtins.protocols)
    let ownership = defaultArg owner (fun id ->
        if protocols.IsNone && Builtins.protocols |> Array.exists (fun p -> p.Id=id) then Some id else None)
    let items =
        if File.Exists path then JsonSerializer.Deserialize<ResizeArray<Settings>>(File.ReadAllText path)
        else ResizeArray()
    let save () =
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        let temp = path + ".tmp"
        File.WriteAllText(temp,JsonSerializer.Serialize items)
        File.Move(temp,path,true)
    let devices = ResizeArray<Device>()
    let check (resource:Binding) =
        for d in devices do
            if d.Binding |> Option.exists resource.Overlaps then
                invalidOp $"{d.Summary} 正由 {d.Name} 使用，请先关闭或更换配置"
    let make (data:Settings) =
        // Early versions registered both protocols on the device page's own plugin.
        for p in Builtins.protocols do
            let key = "Owner:"+p.Id
            if Config.get data key="devices" then data[key] <- p.Id
        Device(data,save,check,available,ownership)
    do for item in items do devices.Add(make item)
    member _.Protocols = available()
    member _.Export(selected:Device array) =
        let snapshots = selected |> Array.map (fun d ->
            let values = Meter.MeterConfig.portable (Settings(d.Data))
            values.Remove "Id" |> ignore
            for pair in Config.defaults do values.TryAdd(pair.Key,pair.Value) |> ignore
            values)
        JsonSerializer.Serialize({Version=1; Devices=snapshots},JsonSerializerOptions(WriteIndented=true))

    member _.Preview(json:string) =
        let file =
            try JsonSerializer.Deserialize<DeviceFile> json
            with :? JsonException -> invalidOp "无法读取设备设置，请检查 JSON 格式或重新导出文件。"
        if isNull (box file) || file.Version<>1 || isNull file.Devices then
            invalidOp "请选择用“导出设置”保存的设备文件。单独的标识表请在电表面板中导入。"
        let used = HashSet<string>(devices |> Seq.map _.Name,StringComparer.OrdinalIgnoreCase)
        file.Devices |> Array.map (fun data ->
            if isNull data || data.Values |> Seq.exists isNull then invalidOp "文件中有空白设备或缺失的设置值，请检查后再导入。"
            let get = Config.get data
            let original = get "Name"
            let mutable name = original
            let mutable suffix = 1
            while not (used.Add name) do
                name <- $"{original} ({suffix})"
                suffix <- suffix+1
            let error =
                try
                    if String.IsNullOrWhiteSpace original then invalidOp "缺少设备名称"
                    Config.validate get
                    Meter.MeterConfig.portable data |> ignore
                    ""
                with e -> e.Message
            let protocol =
                match get "Protocol" with
                | "" -> "仅接收"
                | id ->
                    match (make data).Definition with
                    | Some p -> p.Title
                    | None -> id+" 不可用，保留配置"
            let change = if original=name then name else original+" → "+name
            let summary = (make data).Summary
            {Name=name;Data=data;Valid=error="";Description= $"{change} · {summary} · {protocol}  {error}"})

    member _.Import(selected:ImportItem array) =
        let start = devices.Count
        try
            for item in selected do
                if not item.Valid then invalidOp item.Description
                let data = Settings(item.Data)
                data["Id"] <- Guid.NewGuid().ToString("N")
                data["Name"] <- item.Name
                items.Add data
                devices.Add(make data)
            save()
        with _ ->
            devices.RemoveRange(start,devices.Count-start)
            items.RemoveRange(start,items.Count-start)
            reraise()

    member _.LayoutFile = path + ".layout"
    member _.Devices = devices.ToArray()
    member private _.Insert(name,data:Settings) =
        data["Name"] <- name
        data["Id"] <- Guid.NewGuid().ToString("N")
        let device = make data
        items.Add data
        devices.Add device
        save()
        device
    member this.Add name = this.Insert(name,Settings())
    member this.Copy (d:Device) = this.Insert(d.Name+" 副本",Meter.MeterConfig.portable (Settings(d.Data)))
    member _.Delete (d:Device) = task {
        do! d.Close()
        d.Release()
        devices.Remove d |> ignore
        items.Remove d.Data |> ignore
        save()
    }
    interface IDisposable with
        member _.Dispose() =
            for device in devices do
                try device.Close().GetAwaiter().GetResult()
                with e -> Diagnostics.Trace.TraceError(e.Message)
                try device.Release()
                with e -> Diagnostics.Trace.TraceError(e.Message)
