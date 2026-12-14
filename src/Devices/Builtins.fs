namespace MyDebugTools.Devices

open MyDebugTools.Contracts

module Builtins =
    let private meter = ElectricMeter.definition (fun () -> [|Meter.Dlt645.definition|])
    let protocols = [|Echo.definition;ModbusProtocol.definition;meter|]
    let plugin (protocol:SimulationProtocol) =
        { new IDesktopPlugin with
            member _.Activate reg =
                let registry = reg :?> IProtocolRegistry
                if obj.ReferenceEquals(protocol,meter) then
                    let extensions = reg :?> IMeterProtocolRegistry
                    extensions.Register Meter.Dlt645.definition
                    registry.Register (ElectricMeter.definition (fun () -> extensions.Available("devices","meterProtocol")))
                else registry.Register protocol }
