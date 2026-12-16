namespace MyDebugTools.Devices.Meter

open System
open System.Security.Cryptography
open Wire

module Gcm =
    let nonce (m:Master) sending (counter:uint32) =
        Array.append (hex (if sending then m.Responder else m.Caller)) (intBytes (int counter))
    let cipher (m:Master) = new AesGcm((Access.unlock m.BlockKey).Value,12)
    let auth (m:Master) control = Array.append [|control|] (Access.unlock m.AuthKey).Value
    let count (data:byte[]) = uint32 (Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data,1)))
    let gmac m sending counter challenge =
        use aes = cipher m
        let tag = Array.zeroCreate<byte> 12
        let aad = Array.append (auth m 0x10uy) challenge
        aes.Encrypt(nonce m sending counter,Array.empty<byte>,Array.empty<byte>,tag,aad)
        Array.concat [[|0x10uy|];intBytes (int counter);tag]

    let verify m challenge (proof:byte[]) =
        if proof.Length<>19 || proof[..2]<>hex "091110" then false
        else
            let counter = count proof[2..]
            if CryptographicOperations.FixedTimeEquals(proof[2..],gmac m false counter challenge) then
                Counters.accept m counter
                true
            else false

    let protect m tag counter (data:byte[]) =
        use aes = cipher m
        let mac = Array.zeroCreate<byte> 12
        let payload = Array.zeroCreate<byte> data.Length
        aes.Encrypt(nonce m true counter,data,payload,mac,auth m 0x30uy)
        tlv tag (Array.concat [[|0x30uy|];intBytes (int counter);payload;mac])

    let envelope (packet:byte[]) =
        let body = fields packet
        if body.Count<>1 then invalidOp "保护报文格式错误。"
        let data = body[packet[0]]
        if data.Length<5 then invalidOp "安全控制或调用计数器不完整。"
        data

    let openPacket (title:byte[]) (key:byte[]) (authKey:byte[]) (packet:byte[]) =
        let data = envelope packet
        if data.Length<18 || data[0]<>0x30uy then invalidOp "需要 Suite 0 加密和认证。"
        use aes = new AesGcm(key,12)
        let counter = count data
        let plain = Array.zeroCreate<byte> (data.Length-17)
        aes.Decrypt(Array.append title data[1..4],data[5..data.Length-13],data[data.Length-12..],plain,Array.append [|data[0]|] authKey)
        let expected =
            match plain[0] with
            | 1uy -> 0x21uy
            | 8uy -> 0x28uy
            | tag -> tag+8uy
        if expected<>packet[0] then invalidOp "服务类型不匹配。"
        counter,plain

    let unprotect m packet =
        openPacket (hex m.Caller) (Access.unlock m.BlockKey).Value (Access.unlock m.AuthKey).Value packet
