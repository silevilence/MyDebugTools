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
