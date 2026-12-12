namespace Temperature

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open MyDebugTools.Contracts

type Plugin() =
    let create (settings:ProtocolSettings) =
        let mutable value =
            match settings.Read() with
            | "" -> 20
            | s when s.StartsWith "1:" -> Int32.Parse(s.Substring 2)
            | _ -> invalidOp "不支持的温度设置版本，请更新插件"
        let mutable job = Task.CompletedTask
        let bytes () = Encoding.ASCII.GetBytes(string (Volatile.Read &value))
        let handlers = ResizeArray<IDisposable>()
        let detach () =
            for subscription in handlers do subscription.Dispose()
            handlers.Clear()
        let panel () =
            detach()
            let label = TextBlock(Text= $"{value} °C")
            let change delta =
                let next = value + delta
                if next>= -50 && next<=150 then
                    try
                        settings.Save($"1:{next}")
                        Volatile.Write(&value,next)
                        label.Text <- $"{value} °C"
                    with e -> label.Text <- e.Message
            let view = StackPanel(Spacing=6.)
            view.Children.Add label
            for title,n in ["升温",1; "降温",-1] do
                let control = Button.create [Button.content title] |> VirtualDom.create :?> Button
                handlers.Add(control.Click.Subscribe(fun _ -> change n))
                view.Children.Add control
            Some (view :> Control)
        let publish (channel:DeviceChannel) = task {
            try
                while not channel.Cancellation.IsCancellationRequested do
                    do! Task.Delay(1000,channel.Cancellation)
                    for peer in channel.Peers() do
                        try do! channel.Send peer.Key (bytes())
                        with _ -> () // The window records failed sends, including disconnected peers.
            with :? OperationCanceledException -> ()
        }
        { ProtocolInstance.create (fun input -> input.Reply(bytes())) with
            Panel=panel
            Dispose=detach
            Start=fun channel -> job <- publish channel
            Stop=fun () -> job }

    interface IDesktopPlugin with
        member _.Activate registry =
            (registry :?> IProtocolRegistry).Register {
                PageId="devices";PointId="protocol";MinVersion=1;MaxVersion=1
                Id="example.temperature.celsius";Title="温度模拟";Create=create
            }
