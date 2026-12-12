namespace MyDebugTools.Devices.Modbus

open System

module RegisterSheet =
    let address (t:Target) =
        if RegisterValue.width t=2 then $"{t.Address}–{t.Address+1}" else string t.Address

    let format (t:Target) = if t.Area<=2 then "位" else RegisterValue.formats[t.Format]
    let order (t:Target) = if RegisterValue.width t=2 then RegisterValue.orders[t.Order] else "—"

    let copy (bank:Registers) (items:Target[]) =
        [| yield "地址\t名称\t类型\t字节顺序\t当前值"
           for t in items do
               yield String.concat "\t" [address t;bank.Name t;format t;order t;bank.Reading t] |]
        |> String.concat Environment.NewLine

    let private lookup label (items:string[]) (text:string) =
        items |> Array.tryFindIndex (fun x -> String.Equals(x,text.Trim(),StringComparison.OrdinalIgnoreCase))
        |> Option.defaultWith (fun () -> invalidOp $"未知{label} {text}")

    // One value per line, or the four data columns with an optional source address.
    let paste (bank:Registers) (selection:Target[]) (text:string) =
        if selection.Length=0 || String.IsNullOrWhiteSpace text then invalidOp "请先选择目标并复制表格或一列数值"
        let lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n')
        let rows = if lines[0].StartsWith("地址\t") then lines[1..] else lines
        if rows.Length=0 || rows.Length>65536 then invalidOp "粘贴行数应在 1 到 65536 之间"
        if selection.Length>1 && selection.Length<>rows.Length then invalidOp "多选时请确保选中行数与粘贴行数一致"
        let mutable cursor = selection[0].Address
        rows |> Array.mapi (fun i line ->
            let target =
                if selection.Length>1 then selection[i]
                else bank.Resolve(selection[0].Area,cursor)
            let edit =
                match line.Split('\t') with
                | [|value|] -> {Target=target;Name=None;Value=Some value}
                | [|_;name;fmt;sequence;value|]
                | [|name;fmt;sequence;value|] ->
                    let f = if fmt="位" && target.Area<=2 then 0 else lookup "类型" RegisterValue.formats fmt
                    if target.Area<=2 && fmt<>"位" then invalidOp "位数据区只能粘贴位值"
                    let o = if f<3 then 0 else lookup "字节顺序" RegisterValue.orders sequence
                    {Target={target with Format=f;Order=o};Name=Some name
                     Value=if value="" then None else Some value}
                | _ -> invalidOp $"第 {i+1} 行格式错误，请粘贴单列数值或名称、类型、字节顺序、当前值四列"
            cursor <- target.Address+RegisterValue.width edit.Target
            edit)
