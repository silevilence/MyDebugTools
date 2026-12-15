namespace MyDebugTools.Devices.Meter

open System

[<CLIMutable>]
type Mapping = {
    Class:int; Ln:string; Label:string
    Source:string; Field:int; Kind:string
    Scale:int; Unit:int
}

[<CLIMutable>]
type Operation = {
    Class:int; Ln:string; Number:int; Label:string; Minimum:int
    Source:string; Field:int; Kind:string; Parameter:string; Constant:string
}

module Obis =
    let clock = "0.0.1.0.0.255"
    let serial = "0.0.96.1.0.255"
    let directory = "0.0.40.0.0.255"
    let metadata cls name label =
        {Class=cls;Ln=name;Label=label;Source="";Field=0;Kind="";Scale=0;Unit=0}
    let common =
        let entry id name scale unit =
            let r = (Values.standard id).Value
            {metadata 3 name r.Name with Source=id;Kind=r.Types[0];Scale=scale;Unit=unit}
        [|
            metadata 8 clock "电表时钟"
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

    let validLn (name:string) =
        not (isNull name) && name.Split('.').Length=6 &&
        (name.Split('.') |> Array.forall (fun x -> match Byte.TryParse x with true,b -> string b=x | _ -> false))
    let validate (items:Mapping[]) =
        let names = Collections.Generic.HashSet<string>(common |> Seq.map _.Ln)
        for m in items do
            if isNull(box m) || not (validLn m.Ln) then invalidOp "OBIS 应为 6 段 0 至 255 的数字。"
            if not (names.Add m.Ln) then invalidOp $"OBIS {m.Ln} 重复或已保留。"
            if String.IsNullOrWhiteSpace m.Label then invalidOp "请填写对象名称。"
            Values.size m.Kind |> ignore
            if Values.identifier m.Source<>m.Source || m.Field<0 || m.Field>=188 then invalidOp "标识或字段序号无效。"
            if m.Class<>1 && m.Class<>3 || (m.Class=3 && m.Kind.StartsWith "Hex") then invalidOp "Register 只能绑定数值字段。"
            if m.Scale< -16 || m.Scale>16 || m.Unit<0 || m.Unit>255 then invalidOp "请检查倍率指数和单位编号。"

    let validateRules (rules:Permission[]) =
        let keys = Collections.Generic.HashSet<string*int>()
        for r in rules do
            if isNull(box r) || not (validLn r.Ln) || r.Attribute<1 || r.Attribute>3 || r.Read<0 || r.Read>3 || r.Write<0 || r.Write>3 then
                invalidOp "请检查 OBIS、属性编号和认证等级。"
            if r.Write>0 && (r.Attribute<>2 || r.Ln=serial || r.Ln=directory) then invalidOp "只能写入值属性。"
            if not (keys.Add((r.Ln,r.Attribute))) then invalidOp "同一属性只能设置一次权限。"

    let standard cls ln number =
        {Class=cls;Ln=ln;Number=number;Label=(if cls=3 then "清零" else "移时");Minimum=0
         Source="";Field=0;Kind="";Parameter="";Constant=""}
    let parameters = [|"Int32";"Float32";"Octets";"固定值"|]
    let validateMethods (items:Operation[]) =
        let keys = Collections.Generic.HashSet<string*int*int>()
        for op in items do
            if isNull(box op) || not (validLn op.Ln) || op.Minimum<0 || op.Minimum>3 ||
               not (List.contains op.Class [1;3;8]) || op.Number<1 || op.Number>127 ||
               not (keys.Add((op.Ln,op.Class,op.Number))) then invalidOp "请检查对象类、OBIS 和方法编号，不能重复。"
            if op.Class=8 then
                if op.Ln<>clock || op.Number<>6 || op.Source<>"" || op.Parameter<>"" then invalidOp "Clock 仅开放方法 6 移时。"
            elif op.Class=3 && op.Number=1 then
                if op.Source<>"" || op.Parameter<>"" then invalidOp "Register 方法 1 仅用于清零。"
            else
                if op.Ln=serial || op.Ln=directory || String.IsNullOrWhiteSpace op.Label ||
                   Values.identifier op.Source<>op.Source || op.Field<0 || op.Field>=188 ||
                   not (Array.contains op.Parameter parameters) then invalidOp "请填写方法名称并选择要写入的标识字段。表号和对象目录不支持赋值。"
                Values.size op.Kind |> ignore
                if op.Parameter="固定值" then
                    Values.normalize {Id=op.Source;Name="";Types=[|op.Kind|];Values=[|op.Constant|]} |> ignore
                elif op.Kind.StartsWith("Hex")<>(op.Parameter="Octets") then invalidOp "Hex 字段请选 Octets 参数，数值字段请选 Int32 或 Float32。"
