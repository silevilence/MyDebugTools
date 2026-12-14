namespace MeterReader

open MyDebugTools.Contracts

/// A second wire format for the same simulated meter. Send '?' to read the energy bytes.
type Plugin() =
    interface IDesktopPlugin with
        member _.Activate registration =
            (registration :?> IMeterProtocolRegistry).Register {
                Id="example.energy";Title="总电能查询示例"
                PageId="devices";PointId="meterProtocol";MinVersion=1;MaxVersion=1
                Probe=fun meter input ->
                    if input.Span[0]<>0x3Fuy then MeterFrame.Unrecognized
                    else MeterFrame.Complete(1,fun () -> meter.ReadValue "00000000")
            }
