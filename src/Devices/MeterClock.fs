namespace MyDebugTools.Devices.Meter

open System
open System.Globalization

module MeterClock =
    let date = "04000101"
    let time = "04000102"
    let isPart id = id=date || id=time
    let isoDay (dt:DateTime) = if dt.DayOfWeek=DayOfWeek.Sunday then 7 else int dt.DayOfWeek
    let parse (lookup:string -> Reading option) =
        match lookup date,lookup time with
        | Some d,Some t when d.Types=[|"BCD4.0"|] && t.Types=[|"BCD3.0"|] ->
            let ymd = d.Values[0].PadLeft(8,'0')
            let text = "20"+ymd[..5]+t.Values[0].PadLeft(6,'0')
            match DateTime.TryParseExact(text,"yyyyMMddHHmmss",CultureInfo.InvariantCulture,DateTimeStyles.None) with
            | true,dt when int ymd[6..]<=7 -> Ok dt
            | _ -> Error "请检查日期和时间。日期填年月日和星期，时间填时分秒，每项各占两位。"
        | _ -> Error "请在标识表中添加日期及周次 04000101（BCD4.0）和时间 04000102（BCD3.0）。"

    let update (dt:DateTime) (r:Reading) =
        let value =
            if r.Id=date then dt.ToString("yyMMdd",CultureInfo.InvariantCulture)+(int dt.DayOfWeek).ToString("00")
            else dt.ToString("HHmmss",CultureInfo.InvariantCulture)
        Values.normalize {r with Values=[|value|]}

    let encode (dt:DateTime) =
        [|9uy;12uy;byte (dt.Year/256);byte dt.Year;byte dt.Month;byte dt.Day;byte (isoDay dt)
          byte dt.Hour;byte dt.Minute;byte dt.Second;0uy;128uy;0uy;0uy|]
    let decode (data:byte[]) =
        if data.Length<>14 || data[..1]<>[|9uy;12uy|] || (data[10]<>0uy && data[10]<>255uy) then invalidOp "请提供精确到秒的日期时间。"
        let dt = DateTime(int data[2]*256+int data[3],int data[4],int data[5],int data[7],int data[8],int data[9])
        if data[6]<>255uy && int data[6]<>isoDay dt then invalidOp "星期与日期不一致。"
        dt
