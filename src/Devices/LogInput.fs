namespace MyDebugTools.Devices.Analysis

open System
open System.Text.RegularExpressions
open System.Threading
open MyDebugTools.Devices.Meter

[<RequireQualifiedAccess>]
type InputMode = Auto | Hex | Pattern of string

module internal LogInput =
    type Origin = { Line:int; Info:string; Channel:string }
    type Packet = { Positions:int[]; Origin:Origin option }

    // The original text is never rewritten. Each byte keeps the index of its first digit.
    let strict (text:string) =
        let positions = ResizeArray<int>()
        let mutable i = 0
        let mutable error = None
        while i<text.Length && error.IsNone do
            if Char.IsWhiteSpace text[i] then i <- i+1
            elif not (Char.IsAsciiHexDigit text[i]) then error <- Some(i,$"第 {i+1} 个字符非法")
            elif i+1=text.Length || Char.IsWhiteSpace text[i+1] then error <- Some(i,$"第 {i+1} 个字符只有半个字节")
            elif not (Char.IsAsciiHexDigit text[i+1]) then error <- Some(i+1,$"第 {i+2} 个字符非法")
            else
                positions.Add i
                i <- i+2
        positions.ToArray(),error

    let bytes (text:string) positions =
        positions |> Array.map (fun p -> Byte.Parse(text.AsSpan(p,2),Globalization.NumberStyles.HexNumber))

    let private words = Regex(@"(?m)^[ \t]*(?:[0-9a-fA-F]{4}){1,2}:[ \t]+|(?:0[xX]|\\[xX])?([0-9a-fA-F]+)")
    let private marker = Regex(@"(?i)7ea|68|fe68|0001")
    let private separator (text:string) first last =
        let mutable i = first
        while i<last && (Char.IsWhiteSpace text[i] || ",，:：-;|_[]{}()".Contains text[i]) do
            i <- i+1
        i=last

    // Do not strip arbitrary non-hex characters and join the two halves of a broken payload.
    let private runs (token:CancellationToken) (text:string) = seq {
        let positions = ResizeArray<int>()
        let mutable last = 0
        let mutable m = words.Match text
        while m.Success do
            token.ThrowIfCancellationRequested()
            let digits = m.Groups[1]
            let finish = m.Index+m.Length
            let mutable start = digits.Index
            // Compact frames sometimes touch a label whose last letter is itself hex.
            if digits.Length>=18 && start>0 && Char.IsAsciiLetter text[start-1] && m.Index=start then
                let head = marker.Match(text,start,digits.Length)
                if head.Success then start <- head.Index
            let count = finish-start
            let whole = not digits.Success || count%2=0 ||
                        (count>=19 && finish<text.Length && Char.IsAsciiLetter text[finish])
            if positions.Count>0 && (not whole || not (separator text last m.Index)) then
                yield positions.ToArray()
                positions.Clear()
            if digits.Success && whole then
                for i in 0..2..count-2 do positions.Add(start+i)
            last <- finish
            m <- m.NextMatch()
        if positions.Count>0 then yield positions.ToArray()
    }

    let private size protocol (input:ReadOnlyMemory<byte>) =
        let b = input.Span
        match protocol with
        | "dlt645.2007" ->
            let mutable start = 0
            while start<min 4 b.Length && b[start]=0xFEuy do start <- start+1
            match Dlt645.frameSize (input.Slice start) with
            | ValueSome n when n>0 && start+n<=b.Length && b[start+n-1]=0x16uy -> start+n
            | _ -> 0
        | "iec46" ->
            match Hdlc.frameLength input with
            | ValueSome n when n>=9 && n<=b.Length && b[n-1]=0x7Euy -> n
            | _ -> 0
        | "iec47" ->
            // Zero cannot start a DLMS APDU. A counter before a real 00 01 header can otherwise consume it.
            match Wire.wrapperHeader input with
            | ValueSome(Some(_,_,n)) when n>0 && n+8<=b.Length && b[8]<>0uy -> n+8
            | _ -> 0
        | _ -> 0

    let private automatic protocol (token:CancellationToken) text = seq {
        for positions in runs token text do
            let data = bytes text positions
            let mutable pos = 0
            while pos<data.Length do
                token.ThrowIfCancellationRequested()
                let length = size protocol (ReadOnlyMemory(data,pos,data.Length-pos))
                if length>0 then
                    yield positions[pos..pos+length-1]
                    pos <- pos+length
                    // One HDLC flag may close a frame and open the next one.
                    if protocol="iec46" && pos<data.Length && data[pos] &&& 0xF0uy=0xA0uy then pos <- pos-1
                else pos <- pos+1
    }

    // Metadata never sets a frame boundary. Endpoints separate conversations after extraction.
    let private stamp = Regex(@"\d{1,2}:\d{2}:\d{2}(?:[.,]\d+)?")
    let private direction = Regex(@"(?i)\b(?:TX|RX|SEND|RECV|RECEIVE|SENT|RECEIVED)\b|接收|发送|收帧|发帧")
    let private endpoint = Regex(@"(?i)\bCOM\d+\b|(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?")
    let private serial = Regex(@"(?i)\b\d{3,7}[\s,/-]+[5-8][NOEMS][12]\b")

    let private annotate (text:string) groups =
        let mutable line,lineStart,previous,after = 1,0,0,0
        let mutable lastEnd = 0
        let mutable origin:Origin option = None
        [| for (positions:int[]) in groups do
               let first = positions[0]
               for i in after..first-1 do
                   if text[i]='\n' || (text[i]='\r' && text[i+1]<>'\n') then
                       previous <- lineStart
                       lineStart <- i+1
                       line <- line+1
               let start =
                   if lineStart>=lastEnd && text.AsSpan(lineStart,first-lineStart).Trim().IsEmpty then previous
                   else lineStart
               let beginAt = min first (max lastEnd start)
               let prefix = text.Substring(beginAt,first-beginAt)
               let prior = origin |> Option.filter (fun o -> o.Line=line)
               let endpoints =
                   endpoint.Matches prefix |> Seq.map (fun m -> m.Value.ToUpperInvariant())
                   |> Seq.sort |> String.concat " ↔ "
               let channel =
                   if endpoints<>"" then endpoints
                   else prior |> Option.map _.Channel |> Option.defaultValue ""
               let info =
                   [stamp.Match(prefix).Value;channel;serial.Match(prefix).Value;direction.Match(prefix).Value]
                   |> List.filter ((<>) "") |> String.concat " · "
               if prior.IsNone || info<>channel || endpoints<>"" then
                   origin <- Some {Line=line;Info=info;Channel=channel}
               yield {Positions=positions;Origin=origin}
               after <- first
               lastEnd <- Array.last positions+2 |]

    let private custom pattern (token:CancellationToken) (text:string) =
        if String.IsNullOrWhiteSpace pattern then Error(0,"请填写提取规则")
        else
            try
                let regex = Regex(pattern,RegexOptions.Multiline,TimeSpan.FromMilliseconds 200.)
                let index =
                    let named = regex.GroupNumberFromName "data"
                    if named>=0 then named elif regex.GetGroupNumbers().Length>1 then 1 else 0
                let groups = ResizeArray<int[]>()
                let mutable problem = None
                let mutable m = regex.Match text
                while m.Success && problem.IsNone do
                    token.ThrowIfCancellationRequested()
                    let g = m.Groups[index]
                    if g.Success && g.Length>0 then
                        match runs token g.Value |> Seq.toList with
                        | [positions] when separator g.Value 0 positions[0] || positions[0]=2 && g.Value.StartsWith("0x",StringComparison.OrdinalIgnoreCase) ->
                            if separator g.Value (Array.last positions+2) g.Length then groups.Add(positions |> Array.map ((+) g.Index))
                            else problem <- Some(g.Index,"提取结果末尾不是完整字节")
                        | _ -> problem <- Some(g.Index,"规则需捕获完整的十六进制报文，请检查 data 分组")
                    m <- m.NextMatch()
                match problem with
                | Some e -> Error e
                | None when groups.Count=0 -> Error(0,"规则没有匹配到报文")
                | None -> Ok (annotate text groups)
            with
            | :? ArgumentException -> Error(0,"提取规则不是有效的正则表达式")
            | :? RegexMatchTimeoutException -> Error(0,"提取规则匹配超时，请简化正则表达式")

    let extract mode protocol token text =
        match mode with
        | InputMode.Pattern pattern -> custom pattern token text
        | _ ->
            match strict text with
            | [||],None -> Error(0,"请输入十六进制报文或通信日志")
            | positions,None -> Ok [|{Positions=positions;Origin=None}|]
            | _,Some (at,reason) when mode=InputMode.Hex -> Error(at,reason)
            | _,Some (at,reason) ->
                let packets = automatic protocol token text |> annotate text
                if packets.Length=0 then Error(at,$"未找到完整报文。按纯十六进制检查，{reason}")
                else Ok packets
