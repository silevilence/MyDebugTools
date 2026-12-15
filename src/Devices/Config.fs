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
        "ListenIP","127.0.0.1"; "ListenPort","9000"; "Limit","32"
        "Host","127.0.0.1"; "RemotePort","9000"; "LocalIP",""; "LocalPort",""
        "Timeout","5000";"Retry","关";"Interval","2000"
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

    let validate get =
        let range key label max = number label 1 max (get key) |> ignore
        match get "Mode" with
        | "UDP" ->
            endpoint "本地" (get "UdpAddress") (get "UdpPort") |> ignore
            udpTarget get |> ignore
        | "串口" ->
            if String.IsNullOrWhiteSpace(get "Port") then invalidOp "请选择串口"
            range "Gap" "分帧间隔" Int32.MaxValue
            range "Baud" "波特率" Int32.MaxValue
            number "数据位" 5 8 (get "Bits") |> ignore
            let check key caption parse =
                try parse (get key) |> ignore
                with
                | :? ArgumentException | :? OverflowException -> invalidOp $"请重新选择串口的{caption}。"
            check "Parity" "校验位" (fun s -> Enum.Parse<Parity>(s:string))
            check "Stop" "停止位" (fun s -> Enum.Parse<StopBits>(s:string))
            check "Flow" "流控方式" (fun s -> Enum.Parse<Handshake>(s:string))
        | "TCP Server" ->
            endpoint "监听" (get "ListenIP") (get "ListenPort") |> ignore
            range "Limit" "最大连接数" 65535
        | "TCP Client" ->
            if Uri.CheckHostName(get "Host")=UriHostNameType.Unknown then invalidOp "请填写远端主机名或 IP"
            range "RemotePort" "远端端口" 65535
            range "Timeout" "连接超时" Int32.MaxValue
            if get "Retry"="开" then range "Interval" "重试间隔" Int32.MaxValue
            if get "LocalPort"<>"" then range "LocalPort" "本地端口" 65535
            if get "LocalIP"<>"" then endpoint "本地" (get "LocalIP") "1" |> ignore
        | _ -> invalidOp "未知通信方式"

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
