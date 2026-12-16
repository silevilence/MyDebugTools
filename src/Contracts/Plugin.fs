namespace MyDebugTools.Contracts

open System
open Avalonia.Controls

type TargetArchitecture = X86 | X64

type TargetSource = DllFile of string | ProcessId of int

type DebugTarget = {
    Source: TargetSource
    Architecture: TargetArchitecture
    DotNetPath: string
}

type Page = {
    Id: string
    Title: string
    Create: unit -> Control
}

type DllTabView = {
    Content: Control
    OpenFile: string -> unit
    Close: unit -> unit
}

type DllTab = {
    PageId: string
    PointId: string
    MinVersion: int
    MaxVersion: int
    Title: string
    Create: unit -> DllTabView
}

type DllTabPoint = {
    PageId: string
    PointId: string
    Version: int
}

/// A menu action receives the provider's current selection at invocation time.
type MenuPoint = {
    PageId: string
    PointId: string
    Version: int
    Selection: unit -> string
}

type MenuExtension = {
    PageId: string
    PointId: string
    MinVersion: int
    MaxVersion: int
    Title: string
    Invoke: string -> string
}

type MonitorSession = {
    Target: unit -> string option
    Stop: unit -> System.Threading.Tasks.Task
}

/// Resources owned by an activation are released together when it stops.
type Registration =
    abstract CurrentTarget: unit -> DebugTarget option
    abstract Page: Page -> unit
    abstract DllTab: DllTab -> unit
    abstract DllTabPoint: DllTabPoint -> unit
    abstract MenuPoint: MenuPoint -> unit
    abstract MenuAction: MenuExtension -> unit
    abstract Monitor: MonitorSession -> unit
    abstract Own: IDisposable -> unit

/// Optional addition to the original registration contract.
type IPageDocumentation =
    abstract Describe: pageId: string * description: string -> unit

module PageDocumentation =
    let describe (registry: Registration) pageId description =
        match registry with
        | :? IPageDocumentation as docs -> docs.Describe(pageId, description)
        | _ -> ()

type IDesktopPlugin =
    abstract Activate: Registration -> unit

type DevicePeer = { Key: string; Address: string }

type DeviceChannel = {
    DeviceId: string
    Mode: string
    Cancellation: Threading.CancellationToken
    Peers: unit -> DevicePeer array
    Send: string -> byte[] -> Threading.Tasks.Task
}

type DeviceInput = {
    Channel: DeviceChannel
    Time: DateTimeOffset
    Source: DevicePeer
    Bytes: byte[]
    Reply: byte[] -> Threading.Tasks.Task
}

type ProtocolSettings = {
    Read: unit -> string
    Save: string -> unit
    Running: unit -> bool
}

type ProtocolInstance = {
    Panel: unit -> Control option
    Start: DeviceChannel -> unit
    ConnectionsChanged: unit -> unit
    Receive: DeviceInput -> Threading.Tasks.Task
    Stop: unit -> Threading.Tasks.Task
    Dispose: unit -> unit
}

module ProtocolInstance =
    let create receive = {
        Panel = fun () -> None
        Start = ignore
        ConnectionsChanged = ignore
        Receive = receive
        Stop = fun () -> Threading.Tasks.Task.CompletedTask
        Dispose = ignore
    }

type SimulationProtocol = {
    Id: string
    Title: string
    PageId: string
    PointId: string
    MinVersion: int
    MaxVersion: int
    Create: ProtocolSettings -> ProtocolInstance
}

type ProtocolPoint = {
    PageId: string
    PointId: string
    Version: int
    Changed: unit -> unit
    Affected: string option -> string array
    StopDevices: string option -> Threading.Tasks.Task
}

/// Optional registration capability. Existing desktop plugins remain binary compatible.
type IProtocolRegistry =
    abstract Publish: ProtocolPoint -> unit
    abstract Register: SimulationProtocol -> unit
    abstract Available: string * string -> SimulationProtocol array
    abstract Owner: string -> string option

/// A probe must not mutate the meter. Only the selected complete frame is executed.
[<RequireQualifiedAccess>]
type MeterFrame =
    | Unrecognized
    | Incomplete
    | Complete of length:int * respond:(unit -> byte[] option)

type MeterContext = {
    Address: string
    LittleEndian: bool
    AllowFE: bool
    WritePassword: string option
    ReadValue: string -> byte[] option
    WriteValue: string -> byte[] -> Result<unit,string>
}

type MeterProtocol = {
    Id: string
    Title: string
    PageId: string
    PointId: string
    MinVersion: int
    MaxVersion: int
    Probe: MeterContext -> ReadOnlyMemory<byte> -> MeterFrame
}

/// Subprotocols share one device and one meter image.
type IMeterProtocolRegistry =
    abstract Publish: ProtocolPoint -> unit
    abstract Register: MeterProtocol -> unit
    abstract Available: string * string -> MeterProtocol array

module AnalyzerPoint =
    [<Literal>]
    let Page = "protocol.analyzer"
    [<Literal>]
    let Parsers = "parser"
    let BuiltinIds = Set.ofList ["dlt645.2007";"iec46";"iec47"]
    [<Literal>]
    let Version = 1

[<RequireQualifiedAccess>]
type ParseStatus = Success | Partial | Error | Incomplete | Unknown

/// All field and diagnostic offsets are relative to the first byte of this frame.
type ParsedField = { Name:string; Data:string; Note:string; Start:int; Length:int }
type ParseProblem = { Message:string; At:int; Count:int }
type ParsedFrame = {
    Length:int
    Status:ParseStatus
    Direction:string
    Summary:string
    Fields:ParsedField list
    Xml:string option
    Problems:ParseProblem list
    Sensitive:bool
}

[<RequireQualifiedAccess>]
type ParseStep =
    | Unknown
    | NeedMore of reason:string
    | Frame of ParsedFrame

type ParseInput = {
    Bytes:ReadOnlyMemory<byte>
    Offset:int
    Number:int
    Cancellation:Threading.CancellationToken
}
type ParserOption = { OptionKey:string; Label:string; Secret:bool }
type ProtocolParser = {
    Id:string
    Title:string
    PageId:string
    PointId:string
    MinVersion:int
    MaxVersion:int
    Options:ParserOption list
    ProducesXml:bool
    /// Start a fresh conversation for each run. Never retain the supplied options.
    Begin: Map<string,string> -> (ParseInput -> ParseStep)
}

type IParserRegistry =
    abstract Publish: pageId:string * pointId:string * version:int * changed:(unit -> unit) -> unit
    abstract Register: ProtocolParser -> unit
    abstract Available: pageId:string * pointId:string -> (string * ProtocolParser)[]
