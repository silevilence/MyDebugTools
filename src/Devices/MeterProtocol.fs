namespace MyDebugTools.Devices

open System
open System.Collections.Generic
open System.Threading.Tasks
open MyDebugTools.Contracts
open MyDebugTools.Devices.Meter

module ElectricMeter =
    let id = "devices.meter"

    // All decoders probe the same offset. Only one may commit a write or send a reply.
    let private parse (decoders:MeterProtocol[]) context stream (bytes:byte[]) =
        let answers = ResizeArray<byte[]>()
        let mutable offset = 0
        let mutable waiting = false
        while offset<bytes.Length && not waiting do
            let input = ReadOnlyMemory<byte>(bytes,offset,bytes.Length-offset)
            let mutable partial = false
            let mutable consumed = 0
            for protocol in decoders do
                if consumed=0 then
                    match protocol.Probe context input with
                    | MeterFrame.Unrecognized -> ()
                    | MeterFrame.Incomplete -> partial <- true
                    | MeterFrame.Complete(n,respond) ->
                        if n<1 || n>input.Length then invalidOp $"{protocol.Title} 解析出的帧长度为 {n} 字节，应在 1 至 {input.Length} 字节之间。"
                        consumed <- n
                        respond() |> Option.iter answers.Add
            if consumed>0 then offset <- offset+consumed
            elif partial && stream && input.Length<65536 then waiting <- true
            else offset <- offset+1
        answers,bytes[offset..]

    let private create (extensions:unit -> MeterProtocol[]) settings =
        let meter = Meter(settings)
        let iec = Iec meter
        let available key = Array.append (iec.Protocols key) (extensions())
        let buffers = Dictionary<string,int64*byte[]>()
        let mutable peers = fun () -> Array.empty<DevicePeer>
        let selected key =
            let enabled = meter.Options.Enabled
            available key |> Array.filter (fun p -> Array.contains p.Id enabled)
        let start (channel:DeviceChannel) =
            if Array.isEmpty (selected "") then invalidOp "所选通信协议都不可用。请在“插件管理”中启用对应插件，或在“电表设置”中改选其他协议。"
            peers <- channel.Peers
        let trim () =
            lock buffers (fun () ->
                let live = peers()
                iec.Trim(fun key -> live |> Array.exists (fun p -> p.Key=key))
                for key in Seq.toArray buffers.Keys do
                    if not (Array.exists (fun peer -> peer.Key=key) live) then buffers.Remove key |> ignore)
        let receive (input:DeviceInput) : Task = task {
            let stream = input.Channel.Mode.StartsWith("TCP",StringComparison.Ordinal)
            let key = input.Source.Key
            let answers =
                lock buffers (fun () ->
                    let now = Environment.TickCount64
                    let bytes =
                        match buffers.TryGetValue key with
                        | true,(since,prior) when now-since<3000L -> Array.append prior input.Bytes
                        | _ -> input.Bytes
                    buffers.Remove key |> ignore
                    if not stream then iec.Trim(fun _ -> true)
                    let replies,tail = parse (selected key) meter.Context stream bytes
                    if tail.Length>0 then buffers[key] <- now,tail
                    replies)
            for answer in answers do do! input.Reply answer
        }
        { ProtocolInstance.create receive with
            Start=start
            Panel=fun () -> Some(MeterPanel.create meter (fun () -> available ""))
            ConnectionsChanged=trim
            Stop=fun () ->
                peers <- fun () -> Array.empty
                buffers.Clear()
                iec.Clear()
                meter.Diagnostic <- ""
                Task.CompletedTask
            Dispose=meter.Flush }

    let definition available : SimulationProtocol =
        {Id=id;Title="模拟电表";PageId="devices";PointId="protocol";MinVersion=1;MaxVersion=1;Create=create available}
