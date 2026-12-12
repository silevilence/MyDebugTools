module DeviceTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open MyDebugTools.Devices
open Xunit

let local port = IPEndPoint(IPAddress.Loopback, port)
let portOf (udp: UdpClient) = (udp.Client.LocalEndPoint :?> IPEndPoint).Port
let freePort () =
    use probe = new UdpClient(local 0)
    portOf probe

let path () = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "devices.json")
let wait f = Assert.True(SpinWait.SpinUntil(Func<bool>(f), 4000), "等待设备超时")

[<Fact>]
let ``仅接收保留每个 UDP 数据报，重启不打开设备`` () = task {
    let file = path()
    use page = new Fleet(file)
    let d = page.Add "读卡器"
    let port = freePort()
    d.Set("UdpPort", string port)
    d.Open()
    use sender = new UdpClient(local 0)
    let bytes = [|0uy;255uy|]
    sender.Send(bytes, local port) |> ignore
    wait (fun () -> d.Received = 1L)
    Assert.Equal<byte>(bytes, d.Logs |> Array.last |> _.Bytes)
    Assert.False(sender.Client.Poll(50000,SelectMode.SelectRead))
    do! d.Close()
    use again = new Fleet(file)
    let saved = Assert.Single again.Devices
    Assert.Equal(string port, saved.Get "UdpPort")
    Assert.False saved.Running
    use other = new UdpClient(local port)
    return ()
}

[<Fact>]
let ``副本独立，资源冲突仅在开启时拦截`` () = task {
    use page = new Fleet(path())
    let a = page.Add "原机"
    a.Set("UdpPort",string(freePort()))
    a.Open()
    let b = page.Copy a
    Assert.NotEqual<string>(a.Id,b.Id)
    b.Set("UdpAddress","0.0.0.0")
    let err = Assert.Throws<InvalidOperationException>(fun () -> b.Open())
    Assert.Contains("原机",err.Message)
    Assert.True(a.Running && not b.Running)
    do! page.Delete a
    b.Open()
    Assert.True b.Running
}
