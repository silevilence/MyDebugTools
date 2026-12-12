namespace MyDebugTools.Devices

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open MyDebugTools.Contracts

module Echo =
    let definition = {
        Id="devices.echo"; Title="原路回显"; PageId="devices"; PointId="protocol"
        MinVersion=1; MaxVersion=1
        Create=fun _ -> ProtocolInstance.create (fun input -> input.Reply input.Bytes)
    }

type Route = { Peer: DevicePeer; Write: byte[] -> Task }

/// A route belongs to a single opening of the device, never to its saved address.
type Session(id,mode, instance:ProtocolInstance, token:CancellationToken, log) =
    let routes = ConcurrentDictionary<string,Route>()
    let send address (write:byte[] -> Task) bytes : Task = task {
        try
            token.ThrowIfCancellationRequested()
            do! write bytes
            log "发送" address (Array.copy bytes)
        with e ->
            log "发送失败" (address+" · "+e.Message) [||]
            return raise e
    }
    let channel = {
        DeviceId=id; Mode=mode; Cancellation=token
        Peers=fun () -> routes.Values |> Seq.map _.Peer |> Seq.toArray
        Send=fun key bytes ->
            match routes.TryGetValue key with
            | true,r -> send r.Peer.Address r.Write bytes
            | _ -> send key (fun _ -> invalidOp "未配置目标或连接已失效") bytes
    }
    member _.Channel = channel
    member _.Add route =
        routes[route.Peer.Key] <- route
        instance.ConnectionsChanged()
    member _.Remove key =
        routes.TryRemove(key:string) |> ignore
        instance.ConnectionsChanged()
    member _.Receive(route,bytes) =
        token.ThrowIfCancellationRequested()
        let time = DateTimeOffset.Now
        log "接收" route.Peer.Address (Array.copy bytes)
        instance.Receive {
            Channel=channel; Time=time; Source=route.Peer; Bytes=bytes
            Reply=send route.Peer.Address route.Write
        }
