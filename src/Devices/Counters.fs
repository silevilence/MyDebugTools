namespace MyDebugTools.Devices.Meter

open System
open System.IO
open System.Threading
open System.Security.Cryptography

/// The nonce domain is the sender title and encryption key, independent of
/// transport, authentication key and device settings snapshots.
module Counters =
    let private folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MyDebugTools","IEC")
    let private identity (m:Master) sending =
        let key = (Access.unlock m.BlockKey).Value
        let title = Convert.FromHexString (if sending then m.Responder else m.Caller)
        let id = SHA256.HashData(Array.append title key) |> Convert.ToHexString
        let owner = if sending then m.Owner else "receive"
        id,owner

    let private change m sending (create:int64 option) update =
        let id,owner = identity m sending
        if String.IsNullOrWhiteSpace owner then invalidOp "缺少发送身份，请重新配置。"
        use mutex = new Mutex(false,"Local\\MyDebugTools.IEC."+id)
        try mutex.WaitOne() |> ignore
        with :? AbandonedMutexException -> ()
        try
            let path = Path.Combine(folder,id)
            let write value =
                Directory.CreateDirectory folder |> ignore
                let payload = Text.Encoding.UTF8.GetBytes($"{id}|{owner}|{value}") |> Access.protect
                let temp = path+".new"
                do
                    use stream = new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)
                    stream.Write(Text.Encoding.ASCII.GetBytes payload)
                    stream.Flush true
                File.Move(temp,path,true)
            let prev =
                if File.Exists path then
                    match Access.unlock (File.ReadAllText path) with
                    | Some data ->
                        match (Text.Encoding.UTF8.GetString data).Split('|') with
                        | [|hash;other;value|] when hash=id && other=owner -> Int64.Parse value
                        | _ -> invalidOp "安全身份冲突，请更换系统标题或加密密钥。"
                    | None -> invalidOp "无法恢复计数，请更换安全配置。"
                else
                    match create with
                    | Some n -> write n;n
                    | None -> invalidOp "缺少计数记录，请更换安全配置。"
            let next = update prev
            if next>int64 UInt32.MaxValue then invalidOp "计数已耗尽，请更换安全配置。"
            if next>prev then write next
            next
        finally mutex.ReleaseMutex()

    let initialize m =
        if Access.needsKeys m && not (Access.missing m) then
            for sending in [true;false] do
                let first = if sending then m.FirstSend else m.FirstReceive
                let floor = int64 first-1L
                change m sending (if m.Registered then None else Some floor) (max floor) |> ignore
            {m with Registered=true}
        else m

    let current m sending = change m sending None id
    let next m = uint32 (change m true None ((+) 1L))
    let accept m (counter:uint32) =
        change m false None (fun prev ->
            if int64 counter<=prev then invalidOp "拒绝旧计数或重放报文。"
            int64 counter) |> ignore
