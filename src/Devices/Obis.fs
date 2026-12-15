namespace MyDebugTools.Devices.Meter

open System

[<CLIMutable>]
type Mapping = {
    Class:int; Ln:string; Label:string
    Source:string; Field:int; Kind:string
    Scale:int; Unit:int
}

module Obis =
    let serial = "0.0.96.1.0.255"
    let directory = "0.0.40.0.0.255"
    let metadata cls name label =
        {Class=cls;Ln=name;Label=label;Source="";Field=0;Kind="";Scale=0;Unit=0}
    let common =
        let entry id name scale unit =
            let r = (Values.standard id).Value
            {metadata 3 name r.Name with Source=id;Kind=r.Types[0];Scale=scale;Unit=unit}
        [|
            metadata 15 directory "当前关联"
            metadata 1 serial "表号"
            for group in 1..2 do
                for rate in 0..4 do entry $"000{group}0{rate}00" $"1.0.{group}.8.{rate}.255" 1 30
            for group,code,scale,unit in [1,12,-1,35;2,11,-3,33;3,16,-1,27;4,131,-1,29;5,9,-1,28;6,13,-3,255] do
                for phase in (if group<=2 then 1 else 0)..3 do
                    entry $"020{group}0{phase}00" $"1.0.{code+phase*20}.7.0.255" scale unit
            entry "02800002" "1.0.14.7.0.255" -2 44
        |]
    let unitName = function
        | 27 -> "W" | 28 -> "VA" | 29 -> "var" | 30 -> "Wh"
        | 33 -> "A" | 35 -> "V" | 44 -> "Hz" | 255 -> "无量纲"
        | n -> $"单位 {n}"
