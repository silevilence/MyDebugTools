namespace MyDebugTools.Devices.Meter

open System
open System.Security.Cryptography

[<CLIMutable>]
type Master = { Client:int; Auth:int; Secret:string }

[<CLIMutable>]
type Permission = { Ln:string; Attribute:int; Read:int; Write:int }

module Access =
    let guest = {Client=16;Auth=0;Secret=""}
    let protect (data:byte[]) =
        ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser) |> Convert.ToBase64String
    let unlock (value:string) =
        try
            if String.IsNullOrEmpty value then None
            else Some (ProtectedData.Unprotect(Convert.FromBase64String value,null,DataProtectionScope.CurrentUser))
        with
        | :? FormatException | :? CryptographicException -> None
    let withoutSecrets (m:Master) = {m with Secret=""}
    let validateMasters (masters:Master[]) =
        let ids = Collections.Generic.HashSet<int>()
        for m in masters do
            if isNull(box m) || m.Client<1 || m.Client>65535 || not (ids.Add m.Client) then invalidOp "主站地址无效或重复。"
            if not (List.contains m.Auth [0;1]) then invalidOp "主站认证方式无效。"
    let missing m = m.Auth<>0 && (unlock m.Secret).IsNone
    let allowed level minimum = minimum>0 && level>=minimum
    let rule (rules:Permission[]) name attr =
        rules |> Array.tryFind (fun r -> r.Ln=name && r.Attribute=attr) |> Option.defaultValue {Ln=name;Attribute=attr;Read=1;Write=0}
