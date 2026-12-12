namespace MyDebugTools.Devices

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks

module Tcp =
    let private connection (session:Session) (client:TcpClient) (token:CancellationToken) = task {
        let key = Guid.NewGuid().ToString("N")
        let label = string client.Client.RemoteEndPoint + " #" + key.Substring(0,8)
        use stream = client.GetStream()
        let gate = new SemaphoreSlim(1,1)
        let route = {
            Peer={Key=key;Address=label}
            Write=fun bytes -> task {
                do! gate.WaitAsync token
                try do! stream.WriteAsync(ReadOnlyMemory bytes,token)
                finally gate.Release() |> ignore
            }
        }
        try
            session.Add route
            let buffer = Array.zeroCreate<byte> 16384
            let mutable connected = true
            while connected && not token.IsCancellationRequested do
                let! n = stream.ReadAsync(buffer.AsMemory(),token)
                if n=0 then connected <- false
                else do! session.Receive(route,buffer[..n-1])
        finally
            stream.Close()
            session.Remove key
    }

    let client get reserve state log =
        let host = get "Host"
        if Uri.CheckHostName(host)=UriHostNameType.Unknown then invalidOp "请填写远端主机名或 IP"
        let port = Config.number "远端端口" 1 65535 (get "RemotePort")
        let timeout = Config.number "连接超时" 1 Int32.MaxValue (get "Timeout")
        let retry = get "Retry"="开"
        let interval = if retry then Config.number "重试间隔" 1 Int32.MaxValue (get "Interval") else 0
        let local =
            match get "LocalIP",get "LocalPort" with
            | "","" -> None
            | a,p ->
                let address = if a="" then (if host.Contains ':' then "::" else "0.0.0.0") else a
                let ep = Config.endpoint "本地" address (if p="" then "1" else p)
                if p="" then ep.Port <- 0 else reserve(Network("TCP",ep))
                Some ep
        state "连接中"
        (null : IDisposable), fun (session:Session) -> task {
            let token = session.Channel.Cancellation
            while not token.IsCancellationRequested do
                state "连接中"
                try
                    use socket =
                        match local with
                        | Some endpoint -> new TcpClient(endpoint)
                        | None -> new TcpClient()
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                    deadline.CancelAfter timeout
                    do! socket.ConnectAsync(host,port,deadline.Token)
                    state "已连接"
                    log "已连接" (string socket.Client.RemoteEndPoint) [||]
                    do! connection session socket token
                    if not token.IsCancellationRequested then raise (IOException("远端已断开"))
                with
                | e when not token.IsCancellationRequested &&
                         (e :? SocketException || e :? IOException || e :? OperationCanceledException) ->
                    let reason = if e :? OperationCanceledException then "连接超时" else e.Message
                    if not retry then invalidOp reason
                    state ("重连中 · "+reason)
                    log "重连中" reason [||]
                    do! Task.Delay(interval,token)
        }

    let server get reserve state log =
        let endpoint = Config.endpoint "监听" (get "ListenIP") (get "ListenPort")
        let limit = Config.number "最大连接数" 1 65535 (get "Limit")
        reserve (Network("TCP",endpoint))
        let listener = new TcpListener(endpoint, ExclusiveAddressUse=true)
        try listener.Start()
        with _ ->
            listener.Stop()
            reraise()
        state "监听中"
        listener :> IDisposable, fun (session:Session) -> task {
            use group = CancellationTokenSource.CreateLinkedTokenSource session.Channel.Cancellation
            let token = group.Token
            let clients = ResizeArray<Task>()
            let serve (socket:TcpClient) = task {
                use client = socket
                let source = string client.Client.RemoteEndPoint
                log "已连接" source [||]
                try do! connection session client token
                with e ->
                    if not token.IsCancellationRequested then log "连接错误" (source+" · "+e.Message) [||]
                log "断开" source [||]
            }
            let mutable failure = None
            try
                while not token.IsCancellationRequested do
                    let! socket = listener.AcceptTcpClientAsync token
                    clients.RemoveAll(fun t -> t.IsCompleted) |> ignore
                    if clients.Count >= limit then
                        log "已达连接上限" (string socket.Client.RemoteEndPoint) [||]
                        socket.Dispose()
                    else clients.Add(serve socket)
            with e -> failure <- Some e
            group.Cancel()
            do! Task.WhenAll clients
            failure |> Option.iter raise
        }
