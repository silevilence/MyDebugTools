namespace MyDebugTools.Devices

open System
open System.Collections.Generic
open System.Threading.Tasks
open MyDebugTools.Contracts
open MyDebugTools.Devices.Modbus

module ModbusProtocol =
    let private word (bytes:byte[]) i = int bytes[i]*256 + int bytes[i+1]
    let private pair n = [|byte (n >>> 8); byte n|]

    let private execute (bank:Registers) (pdu:byte[]) =
        let code = int pdu[0]
        let error n = [|byte (code ||| 128); n|]
        let address () = word pdu 1
        let count () = word pdu 3
        let validRange () = address()+count() <= 65536
        match code with
        | 1 | 2 | 3 | 4 ->
            let bits = code<=2
            let maximum = if bits then 2000 else 125
            if pdu.Length<>5 || count()<1 || count()>maximum then error 3uy
            elif not (validRange()) then error 2uy
            else
                let values = bank.Read(code,address(),count())
                let data =
                    if bits then
                        let packed = Array.zeroCreate<byte> ((values.Length+7)/8)
                        for i = 0 to values.Length-1 do
                            packed[i/8] <- packed[i/8] ||| byte (values[i] <<< (i%8))
                        packed
                    else Array.collect pair values
                Array.append [|byte code;byte data.Length|] data
        | 5 | 6 ->
            if pdu.Length<>5 then error 3uy
            else
                let raw = word pdu 3
                if code=5 && raw<>0 && raw<>0xff00 then error 3uy
                else
                    if code=5 then bank.Write(1,address(),[|raw >>> 15|])
                    else bank.Write(3,address(),[|raw|])
                    pdu
        | 15 | 16 ->
            let bits = code=15
            let maximum = if bits then 1968 else 123
            if pdu.Length<6 || count()<1 || count()>maximum then error 3uy
            else
                let size = if bits then (count()+7)/8 else count()*2
                if int pdu[5]<>size || pdu.Length<>6+size then error 3uy
                elif not (validRange()) then error 2uy
                else
                    let values = Array.init (count()) (fun i ->
                        if bits then (int pdu[6+i/8] >>> (i%8)) &&& 1
                        else word pdu (6+2*i))
                    bank.Write((if bits then 1 else 3),address(),values)
                    pdu[..4]
        | _ -> error 1uy

    let private checksum (bytes:byte[]) =
        let mutable crc = 0xffff
        for b in bytes do
            crc <- crc ^^^ int b
            for _ in 1..8 do
                crc <- if crc &&& 1=1 then (crc >>> 1) ^^^ 0xa001 else crc >>> 1
        [|byte crc;byte (crc >>> 8)|]

    let private rtu (bank:Registers) (bytes:byte[]) =
        if bytes.Length<4 || bytes.Length>256 || checksum bytes <> [|0uy;0uy|] then None
        elif bytes[0]=0uy then
            if List.contains bytes[1] [5uy;6uy;15uy;16uy] then
                execute bank bytes[1..bytes.Length-3] |> ignore
            None
        elif int bytes[0]<>bank.Station then None
        else
            let reply = Array.append [|bytes[0]|] (execute bank bytes[1..bytes.Length-3])
            Some(Array.append reply (checksum reply))

    let private network (bank:Registers) (bytes:byte[]) =
        if bytes.Length<8 || bytes.Length>260 || word bytes 2<>0 ||
           word bytes 4<>bytes.Length-6 || int bytes[6]<>bank.Station then None
        else
            let pdu = execute bank bytes[7..]
            Some(Array.concat [bytes[..3]; pair (pdu.Length+1); [|bytes[6]|]; pdu])

    // A TCP read can end in the middle of either the header or the payload.
    let private split (partials:Dictionary<string,byte[]>) key (chunk:byte[]) =
        lock partials (fun () ->
            let bytes =
                match partials.TryGetValue key with
                | true,prior -> Array.append prior chunk
                | _ -> chunk
            let frames = ResizeArray<byte[]>()
            let mutable offset = 0
            let mutable reading = true
            while reading && bytes.Length-offset>=6 do
                let length = word bytes (offset+4)
                if length<2 || length>254 then offset <- bytes.Length
                elif bytes.Length-offset<6+length then reading <- false
                else
                    frames.Add bytes[offset..offset+5+length]
                    offset <- offset+6+length
            if offset<bytes.Length then partials[key] <- bytes[offset..]
            else partials.Remove key |> ignore
            frames.ToArray())

    let private create settings =
        let bank = Registers(settings)
        let partials = Dictionary<string,byte[]>()
        let mutable peers = fun () -> Array.empty<DevicePeer>
        let trim () =
            lock partials (fun () ->
                let live = peers()
                for key in Seq.toArray partials.Keys do
                    if not (live |> Array.exists (fun peer -> peer.Key=key)) then partials.Remove key |> ignore)
        let receive (input:DeviceInput) : Task = task {
            let processFrame,frames =
                match input.Channel.Mode with
                | "串口" -> rtu bank,[|input.Bytes|]
                | "UDP" -> network bank,[|input.Bytes|]
                | _ -> network bank,split partials input.Source.Key input.Bytes
            for bytes in frames do
                match processFrame bytes with
                | Some response -> do! input.Reply response
                | None -> ()
        }
        { ProtocolInstance.create receive with
            Panel=fun () -> Some(RegisterPanel.create bank)
            Start=fun channel -> peers <- channel.Peers
            ConnectionsChanged=trim
            Stop=fun () ->
                peers <- fun () -> Array.empty
                partials.Clear()
                Task.CompletedTask
            Dispose=bank.Flush }

    let definition = {
        Id="devices.modbus"; Title="Modbus"; PageId="devices"; PointId="protocol"
        MinVersion=1; MaxVersion=1; Create=create
    }

module Builtins =
    let protocols = [|Echo.definition;ModbusProtocol.definition|]
    let plugin (protocol:SimulationProtocol) =
        { new IDesktopPlugin with
            member _.Activate reg = (reg :?> IProtocolRegistry).Register protocol }
