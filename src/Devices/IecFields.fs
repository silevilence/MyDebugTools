namespace MyDebugTools.Devices.Analysis

open System
open System.Xml.Linq
open MyDebugTools.Contracts

module internal IecFields =
    let private labels = Map.ofList [
        "Service","应用服务"; "Choice","服务类型"; "ContentLength","应用内容长度"
        "ApplicationContext","应用上下文"; "SenderRequirements","发送方 ACSE 要求"
        "ResponderRequirements","应答方 ACSE 要求"; "Mechanism","认证机制"
        "Authentication","认证口令"; "ClientChallenge","客户端挑战"; "ServerChallenge","服务端挑战"
        "CallerTitle","客户端系统标题"; "ResponderTitle","服务端系统标题"
        "AssociationResult","关联结果"; "Diagnostic","关联诊断"; "Reason","释放原因"
        "UserInformationHeader","用户信息头"; "InitiateType","协商类型"; "DedicatedKeyPresent","携带专用密钥"; "DedicatedKey","专用密钥"
        "ResponseAllowedPresent","应答设置"; "ResponseAllowed","允许应答"
        "QualityOfServicePresent","指定服务质量"; "QualityOfService","服务质量"
        "DlmsVersion","DLMS 版本"; "ConformanceTag","能力标记"; "ConformanceLength","能力长度"
        "UnusedBits","未使用位数"; "ProposedConformance","请求能力"; "NegotiatedConformance","协商能力"
        "MaxPduSize","最大 PDU"; "VaaName","VAA 名称"
        "InvokeIdAndPriority","调用标识与优先级"; "ClassId","类标识"; "LogicalName","逻辑名（OBIS）"
        "AttributeId","属性编号"; "MethodId","方法编号"; "AccessSelection","选择性访问"
        "ParameterPresent","方法参数标志"; "ResultChoice","返回类型"; "Result","执行结果"
        "BlockNumber","块序号"; "LastBlock","最后一块"; "RawBlock","块数据"
        "DataAccessError","数据访问错误"; "StateError","状态错误"; "ServiceError","服务错误"
        "SecurityControl","安全控制"; "InvocationCounter","调用计数器"; "Ciphertext","密文"
        "AuthenticationTag","认证标签"; "ProtectedBytes","保护内容"
        "Array","数组"; "Structure","结构体"; "Null","空值"; "Boolean","布尔值"
        "OctetString","字节串"; "VisibleString","可见字符串"; "Utf8String","UTF-8 字符串"
        "DateTime","日期时间"; "Date","日期"; "Time","时间"; "DerivedValue","换算值"
        "Enum","枚举"; "BitString","位串"
        "Int8","8 位有符号整数"; "UInt8","8 位无符号整数"
        "Int16","16 位有符号整数"; "UInt16","16 位无符号整数"
        "Int32","32 位有符号整数"; "UInt32","32 位无符号整数"
        "Int64","64 位有符号整数"; "UInt64","64 位无符号整数"
        "Float32","单精度浮点数"; "Float64","双精度浮点数" ]

    let private get (x:XElement) key =
        match x.Attribute(XName.Get key) with null -> "" | a -> a.Value

    let private describe (x:XElement) =
        let name = x.Name.LocalName
        let label = Map.tryFind name labels |> Option.defaultValue name
        let meaning = get x "Meaning"
        let value = if x.HasElements then "" else x.Value
        let details = [value;meaning;get x "Source"] |> List.filter ((<>) "") |> String.concat " · "
        match name with
        | "ConformanceBit" ->
            let bit = get x "Bit"
            let state = if get x "Enabled"="true" then "1 · 启用" else "0 · 未启用"
            $"  位 {bit} · {meaning}",state
        | "ProposedConformance" | "NegotiatedConformance" ->
            let n = x.Elements() |> Seq.filter (fun b -> get b "Enabled"="true") |> Seq.length
            label,$"24 位，启用 {n} 项"
        | "Array" | "Structure" -> label,get x "Count"+" 项"
        | "OctetString" when meaning<>"" -> label,meaning
        | "OctetString" -> label,"二进制数据"
        | "ConformanceTag" -> label,"一致性能力位串"
        | "Ciphertext" -> label,"加密的应用层数据"
        | "AuthenticationTag" -> label,"完整性校验标签"
        | "RawBlock" -> label,"应用层分块数据"
        | "UserInformationHeader" -> label,"内层数据 "+value+" 字节"
        | "MaxPduSize" -> label,value+" 字节"
        | "ResponseAllowedPresent" when value="false" -> label,"未指定，默认允许应答"
        | "Authentication" | "DedicatedKey" -> label,"已遮挡"
        | _ when value="true" -> label,"是"
        | _ when value="false" -> label,"否"
        | _ -> label,details

    let private fields (app:XElement) =
        app.Descendants() |> Seq.filter (fun x ->
            let name = x.Name.LocalName
            labels.ContainsKey name || name="ConformanceBit" || name.StartsWith("Tag",StringComparison.Ordinal))

    // Use the same decoded nodes for the field table and XML. Plaintext fields point
    // to their authenticated ciphertext. Cross-frame values have no single offset.
    let append (rows:ResizeArray<ParsedField>) (raw:byte[]) app =
        for x in fields app do
            let name,note = describe x
            let location =
                if x.Attribute(XName.Get "Offset")<>null then Some x
                else x.Ancestors(XName.Get "Decrypted") |> Seq.tryHead
            for source in Option.toList location |> List.filter (fun el -> get el "Offset"<>"") do
                let pos = int (get source "Offset")
                let size = int (get source "Length")
                let data =
                    if x<>source then "解密值"
                    elif x.Name.LocalName="Authentication" || x.Name.LocalName="DedicatedKey" then "••••"
                    elif x.HasElements && size>16 then $"{size} 字节"
                    else Analysis.hex raw[pos..pos+size-1]
                rows.Add {Name=name;Start=pos;Length=size;Data=data;Note=note}

    let combined (app:XElement) =
        fields app |> Seq.map (fun x ->
            let name,note = describe x
            name,get x "Raw",note)
