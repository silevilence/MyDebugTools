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

type Settings = Dictionary<string,string>
type Entry = { Time: DateTimeOffset; Kind: string; Peer: string; Bytes: byte[] }
    with
    member e.Format text =
        let value =
            if text then Text.Encoding.UTF8.GetString(e.Bytes).ReplaceLineEndings("↵")
            else Convert.ToHexString e.Bytes
        let stamp = e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff")
        $"{stamp}   {e.Kind}   {e.Peer}   {e.Bytes.Length} B   {value}"

module Config =
    let defaults = dict [
        "Mode","UDP"; "UdpAddress","127.0.0.1"; "UdpPort","9000"
        "Port",""; "Baud","9600"; "Bits","8"; "Parity","None"; "Stop","One"
        "Flow","None"; "DTR","关"; "RTS","关"; "Gap","30"
        "Target",""; "TargetPort",""
    ]
    let get (data: Settings) key =
        match data.TryGetValue key with
        | true, v -> v
        | _ -> if defaults.ContainsKey key then defaults[key] else ""

    let number label min max (value: string) =
        match Int32.TryParse value with
        | true, n when n >= min && n <= max -> n
        | _ -> invalidOp $"{label}须在 {min} 至 {max} 之间"

    let endpoint label (address: string) port =
        match IPAddress.TryParse address with
        | true, ip -> IPEndPoint(ip, number (label + "端口") 1 65535 port)
        | _ -> invalidOp $"{label}地址须填写 IP 地址"

    let udpTarget get =
        match get "Target", get "TargetPort" with
        | "", "" -> None
        | a, p -> Some(endpoint "默认目标" a p)

type Binding =
    | Serial of string
    | Network of string * IPEndPoint

    member x.Overlaps y =
        match x,y with
        | Serial a, Serial b -> String.Equals(a,b,StringComparison.OrdinalIgnoreCase)
        | Network(p,a), Network(q,b) ->
            let any ip = ip = IPAddress.Any || ip = IPAddress.IPv6Any
            p=q && a.Port=b.Port && a.AddressFamily=b.AddressFamily &&
                (a.Address=b.Address || any a.Address || any b.Address)
        | _ -> false

type Device(data: Settings, save: unit -> unit, check: Binding -> unit, available: unit -> SimulationProtocol array) =
    let mutable binding = None
    let get = Config.get data
    let logs = Queue<Entry>()
    let mutable generation = 0L
    let mutable dropped = 0
    let mutable sent = 0L
    let mutable received = 0L
    let mutable state = "已关闭"
    let mutable active: CancellationTokenSource option = None
    let mutable worker = Task.CompletedTask
    let log kind peer bytes =
        lock logs (fun () ->
            if kind = "发送" then sent <- sent + 1L
            if kind = "接收" then received <- received + 1L
            logs.Enqueue {Time=DateTimeOffset.Now;Kind=kind;Peer=peer;Bytes=bytes}
            generation <- generation + 1L
            if logs.Count > 2000 then
                logs.Dequeue() |> ignore
                dropped <- dropped + 1)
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

    member internal _.Data = data
    member internal _.Binding = if active.IsSome then binding else None
    member _.Summary = if get "Mode"="串口" then get "Port" + " · " + get "Baud" else get "Mode" + " " + get "UdpAddress" + ":" + get "UdpPort"
    member _.Get key = get key
    member _.Set(key,value) =
        if active.IsSome then invalidOp "请先关闭设备"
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
            let protocol = get "Protocol"
            let instance =
                if protocol = "" then ProtocolInstance.create (fun _ -> Task.CompletedTask)
                else
                    match available() |> Array.tryFind (fun p -> p.Id=protocol) with
                    | None -> invalidOp "协议不可用，请检查插件或改选仅接收"
                    | Some p -> p.Create {Read=fun () -> get ("Settings:"+protocol)
                                          Save=fun value -> data["Settings:"+protocol] <- value; save()
                                          Running=fun () -> active.IsSome}
            let resource,run =
                match get "Mode" with
                | "串口" -> serial()
                | "UDP" -> udp()
                | _ -> invalidOp "通信方式不可用"
            let stop = new CancellationTokenSource()
            active <- Some stop
            worker <- Task.Run(Func<Task>(fun () -> task {
                let session = Session(get "Id",get "Mode",instance,stop.Token,log)
                try
                    use _resource = resource
                    instance.Start session.Channel
                    do! run session
                with e ->
                    if not stop.IsCancellationRequested then
                        state <- "通信失败 · " + e.Message
                        log "错误" state [||]
                let failed = not stop.IsCancellationRequested
                stop.Cancel()
                do! instance.Stop()
                instance.Dispose()
                if failed then
                    active <- None
                    stop.Dispose()
            }))
        with e ->
            state <- "开启失败 · " + e.Message
            log "错误" state [||]
            reraise()

    member _.Close() = task {
        match active with
        | None -> ()
        | Some stop ->
            state <- "关闭中"
            stop.Cancel()
            do! worker
            active <- None
            stop.Dispose()
            state <- "已关闭"
    }

type Fleet(path: string, ?protocols:unit -> SimulationProtocol array) =
    let available = defaultArg protocols (fun () -> [|Echo.definition|])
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
    let make data = Device(data,save,check,available)
    do for item in items do devices.Add(make item)
    member _.Protocols = available()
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
    member this.Copy (d:Device) = this.Insert(d.Name+" 副本",Settings(d.Data))
    member _.Delete (d:Device) = task {
        do! d.Close()
        devices.Remove d |> ignore
        items.Remove d.Data |> ignore
        save()
    }
    interface IDisposable with
        member _.Dispose() =
            for device in devices do device.Close().GetAwaiter().GetResult()
