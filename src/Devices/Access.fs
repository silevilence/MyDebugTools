namespace MyDebugTools.Devices.Meter

open System
open System.Security.Cryptography

[<CLIMutable>]
type Master = {
    Client:int; Auth:int; Secret:string; Caller:string; Responder:string
    BlockKey:string; AuthKey:string; Owner:string; Registered:bool; Suite0:bool
    FirstSend:uint32; FirstReceive:uint32
}

[<CLIMutable>]
type Permission = { Ln:string; Attribute:int; Read:int; Write:int }

module Access =
    let guest =
        {Client=16;Auth=0;Secret="";Caller="";Responder="";BlockKey="";AuthKey="";Owner=""
         Suite0=false;FirstSend=1u;FirstReceive=0u;Registered=false}
    let needsKeys m = m.Auth=5 || m.Suite0
    let protect (data:byte[]) =
        ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser) |> Convert.ToBase64String
    let unlock (value:string) =
        try
            if String.IsNullOrEmpty value then None
            else Some (ProtectedData.Unprotect(Convert.FromBase64String value,null,DataProtectionScope.CurrentUser))
        with
        | :? FormatException | :? CryptographicException -> None
    let withoutSecrets (m:Master) = {m with Secret="";BlockKey="";AuthKey="";Owner="";Registered=false}
    let validHex n (text:string) = not (isNull text) && text.Length=2*n && Seq.forall Char.IsAsciiHexDigit text
    let validateMasters (masters:Master[]) =
        let ids = Collections.Generic.HashSet<int>()
        for m in masters do
            if isNull(box m) || m.Client<1 || m.Client>65535 || not (ids.Add m.Client) then invalidOp "请填写 1 至 65535 的主站地址，每个地址只能添加一次。"
            if not (List.contains m.Auth [0;1;2;6;5]) then invalidOp "主站认证方式无效。"
            if (m.Auth=6 || needsKeys m) && (not (validHex 8 m.Caller && validHex 8 m.Responder) ||
                            String.Equals(m.Caller,m.Responder,StringComparison.OrdinalIgnoreCase)) then
                invalidOp "请为主站和电表填写不同的系统标题，各填 16 位十六进制数。"
    let missing m =
        let keyMissing key = (unlock key |> Option.map Array.length)<>Some 16
        (needsKeys m && (keyMissing m.BlockKey || keyMissing m.AuthKey)) ||
        m.Auth<>0 && m.Auth<>5 &&
                     (match unlock m.Secret with
                      | Some data -> data.Length=0 || (m.Auth=2 && data.Length<>16)
                      | None -> true)
    let proof (m:Master) (secret:byte[]) challenge peer verify =
        if m.Auth=2 then
            use aes = Aes.Create()
            aes.Key <- secret
            aes.EncryptEcb((challenge:byte[]),PaddingMode.None)
        else
            let a,b = Convert.FromHexString m.Caller,Convert.FromHexString m.Responder
            let first,second = if verify then a,b else b,a
            SHA256.HashData(Array.concat [secret;first;second;challenge;peer])
    let allowed level minimum = minimum>0 && level>=minimum
    let rule (rules:Permission[]) name attr =
        rules |> Array.tryFind (fun r -> r.Ln=name && r.Attribute=attr) |> Option.defaultValue {Ln=name;Attribute=attr;Read=1;Write=0}
