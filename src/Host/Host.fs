namespace MyDebugTools.Host

open System
open System.Collections.Generic
open System.Threading.Tasks
open CordiSharp
open CordiSharp.Registry
open MyDebugTools.Contracts

type Plugin = {
    Id: string
    Title: string
    Core: bool
    Create: unit -> IDesktopPlugin
}

type ExtensionPointInfo = { Id: string; Kind: string; Version: int; Content: string; Context: string }
type InterfaceInfo = { Id: string; Description: string; Points: ExtensionPointInfo list }

type Host() =
    let mutable target: DebugTarget option = None
    let root = Context.Create()
    let plugins = ResizeArray<Plugin>()
    let active = Dictionary<string, PluginHandle>()
    let pages = Dictionary<string, Page>()
    let descriptions = Dictionary<string, string>()
    let failures = Dictionary<string, string>()
    let relations = Dictionary<string, string list * (string * string) list>()
    let dllTabs = ResizeArray<string * DllTab>()
    let tabPoints = Dictionary<string * string, DllTabPoint>()
    let tabsChanged = Event<unit>()

    let parsers = ResizeArray<string * ProtocolParser>()
    let parserPoints = Dictionary<string * string, int * (unit -> unit)>()
    let notifyParsers () =
        for _,changed in parserPoints.Values do changed()
    let protocols = ResizeArray<string * SimulationProtocol>()
    let meterProtocols = ResizeArray<string * MeterProtocol>()
    let meterPoints = HashSet<string * string>()
    let protocolPoints = Dictionary<string * string,string * ProtocolPoint>()
    let monitors = Dictionary<string, MonitorSession>()
    let points = Dictionary<string * string, MenuPoint>()
    let extensions = ResizeArray<string * MenuExtension>()
    let compatible version minimum maximum = version >= minimum && version <= maximum
    // Device workers can start while the desktop is changing the plugin list.
    let mutable availableMeters : MeterProtocol[] = [||]
    let refreshMeters () =
        let snapshot =
            [| for _,p in meterProtocols do
                   let key = p.PageId,p.PointId
                   if meterPoints.Contains key && compatible (snd protocolPoints[key]).Version p.MinVersion p.MaxVersion then yield p |]
        Threading.Volatile.Write(&availableMeters,snapshot)
    let mismatch title page point minimum maximum actual =
        let required = if minimum = maximum then string minimum else $"{minimum}–{maximum}"
        $"{title} · {page}/{point}：要求版本 {required}，实际版本 {actual}"

    member _.Target with get() = target and set value = target <- value
    member _.DllTabs(pageId, pointId) = [
        match tabPoints.TryGetValue((pageId, pointId)) with
        | true, point ->
            for _, tab in dllTabs do
                if tab.PageId = pageId && tab.PointId = pointId && compatible point.Version tab.MinVersion tab.MaxVersion then
                    yield tab
        | _ -> ()
    ]
    member _.DllTabsChanged = tabsChanged.Publish

    member _.Monitor id = match monitors.TryGetValue id with true, session -> Some session | _ -> None

    member _.Actions pageId = [
        for _, extension in extensions do
            match points.TryGetValue((pageId, extension.PointId)) with
            | true, point when extension.PageId = pageId && compatible point.Version extension.MinVersion extension.MaxVersion ->
                yield extension.Title, fun () -> extension.Invoke(point.Selection())
            | _ -> ()
    ]

    member _.Mismatches owner = [
        for id,p in parsers do
            match parserPoints.TryGetValue((p.PageId,p.PointId)) with
            | true,(version,_) when id=owner && not (compatible version p.MinVersion p.MaxVersion) ->
                yield mismatch p.Title p.PageId p.PointId p.MinVersion p.MaxVersion version
            | _ -> ()
        for id,p in meterProtocols do
            let key = p.PageId,p.PointId
            if id=owner && meterPoints.Contains key then
                let actual = (snd protocolPoints[key]).Version
                if not (compatible actual p.MinVersion p.MaxVersion) then
                    yield mismatch p.Title p.PageId p.PointId p.MinVersion p.MaxVersion actual
        for id, p in protocols do
            match protocolPoints.TryGetValue((p.PageId,p.PointId)) with
            | true, (_,point) when id=owner && not (compatible point.Version p.MinVersion p.MaxVersion) ->
                yield mismatch p.Title p.PageId p.PointId p.MinVersion p.MaxVersion point.Version
            | _ -> ()
        for id, extension in extensions do
            if id = owner then
                match points.TryGetValue((extension.PageId, extension.PointId)) with
                | true, point when not (compatible point.Version extension.MinVersion extension.MaxVersion) ->
                    yield mismatch extension.Title point.PageId point.PointId extension.MinVersion extension.MaxVersion point.Version
                | _ -> ()
        for id, tab in dllTabs do
            if id = owner then
                match tabPoints.TryGetValue((tab.PageId, tab.PointId)) with
                | true, point when not (compatible point.Version tab.MinVersion tab.MaxVersion) ->
                    yield mismatch tab.Title point.PageId point.PointId tab.MinVersion tab.MaxVersion point.Version
                | _ -> ()
    ]

    member _.Failure id = match failures.TryGetValue id with true, reason -> [reason] | _ -> []
    member _.Interfaces = [
        for page in pages.Values do
            let description = match descriptions.TryGetValue page.Id with true, s -> s | _ -> "未声明"
            let published = [
                for KeyValue((pageId,point),(version,_)) in parserPoints do
                    if pageId=page.Id then
                        yield { Id=point; Kind="parser"; Version=version; Content="ProtocolParser"; Context="ParseInput · 本次选项 → ParseStep（字段列表或 XML）" }
                for p in points.Values do
                    if p.PageId = page.Id then
                        yield { Id = p.PointId; Kind = "menu"; Version = p.Version; Content = "MenuExtension"; Context = "Selection() 返回当前选中项字符串" }
                for _,p in protocolPoints.Values do
                    if p.PageId = page.Id then
                        if meterPoints.Contains((p.PageId,p.PointId)) then
                            yield { Id=p.PointId; Kind="meterProtocol"; Version=p.Version; Content="MeterProtocol"; Context="MeterContext · MeterFrame" }
                        else
                            yield { Id=p.PointId; Kind="simulationProtocol"; Version=p.Version; Content="SimulationProtocol"; Context="ProtocolSettings · DeviceChannel · DeviceInput · ProtocolInstance" }
                for p in tabPoints.Values do
                    if p.PageId = page.Id then
                        yield { Id = p.PointId; Kind = "dllTab"; Version = p.Version; Content = "DllTab"; Context = "OpenFile(path) 接收 DLL 路径，Close() 结束文件会话" }
            ]
            yield { Id = page.Id; Description = description; Points = published }
    ]

    member _.Relations id = match relations.TryGetValue id with true, value -> Some value | _ -> None
    member internal _.RestoreRelations(id, previous) =
        match previous with
        | Some value -> relations[id] <- value
        | None -> relations.Remove id |> ignore
    member _.Plugins = plugins |> Seq.toList
    member _.Pages = pages.Values |> Seq.toList
    member _.Enabled id = active.ContainsKey id

    member _.Enable(id, ?activate: Registration -> unit) =
        if not (active.ContainsKey id) then
            let plugin = plugins |> Seq.find (fun p -> p.Id = id)
            // Finish registration before publishing any of this plugin's pages.
            let additions = ResizeArray<Page>()
            let documentation = Dictionary<string, string>()
            let declared = ResizeArray<MenuPoint>()
            let actions = ResizeArray<MenuExtension>()
            let tabs = ResizeArray<DllTab>()
            let tabDeclarations = Dictionary<string * string, DllTabPoint>()
            let readers = ResizeArray<ProtocolParser>()
            let parserDeclarations = Dictionary<string * string, int * (unit -> unit)>()
            let offered = ResizeArray<SimulationProtocol>()
            let meters = ResizeArray<MeterProtocol>()
            let meterKeys = HashSet<string * string>()
            let providers = ResizeArray<ProtocolPoint>()
            let publish (point:ProtocolPoint) =
                if protocolPoints.ContainsKey((point.PageId,point.PointId)) || providers.Exists(fun p -> p.PageId=point.PageId && p.PointId=point.PointId) then
                    invalidOp $"模拟协议扩展点重复：{point.PointId}"
                providers.Add point
            let mutable monitor = None
            let resources = Stack<IDisposable>()
            let release () =
                let errors = ResizeArray<exn>()
                while resources.Count > 0 do
                    try resources.Pop().Dispose()
                    with e -> errors.Add e
                if errors.Count > 0 then raise (AggregateException(errors))
            try
                let register = defaultArg activate (fun reg -> plugin.Create().Activate reg)
                register {
                    new Registration with
                        member _.CurrentTarget() = target
                        member _.DllTab tab = tabs.Add tab
                        member _.DllTabPoint point =
                            let key = point.PageId, point.PointId
                            if tabPoints.ContainsKey key || not (tabDeclarations.TryAdd(key, point)) then
                                invalidOp $"扩展点重复：{point.PageId}/{point.PointId}"
                        member _.Page page =
                            if pages.ContainsKey page.Id || Seq.exists (fun (p: Page) -> p.Id = page.Id) additions then
                                invalidOp $"页面标识重复：{page.Id}"
                            additions.Add page
                        member _.MenuPoint point =
                            let key = point.PageId, point.PointId
                            if points.ContainsKey key || Seq.exists (fun (p: MenuPoint) -> (p.PageId, p.PointId) = key) declared then
                                invalidOp $"扩展点重复：{point.PageId}/{point.PointId}"
                            declared.Add point
                        member _.MenuAction action = actions.Add action
                        member _.Monitor session = monitor <- Some session
                        member _.Own resource = resources.Push resource
                    interface IParserRegistry with
                        member _.Publish(page,point,version,changed) =
                            let key = page,point
                            if parserPoints.ContainsKey key || not (parserDeclarations.TryAdd(key,(version,changed))) then
                                invalidOp $"解析扩展点重复：{page}/{point}"
                        member _.Register p =
                            if String.IsNullOrWhiteSpace p.Id || (id<>AnalyzerPoint.Page && AnalyzerPoint.BuiltinIds.Contains p.Id) ||
                               parsers.Exists(fun (_,v) -> v.Id=p.Id) || readers.Exists(fun v -> v.Id=p.Id) then
                                invalidOp $"解析器标识无效或重复：{p.Id}"
                            readers.Add p
                        member _.Available(page,point) =
                            match parserPoints.TryGetValue((page,point)) with
                            | false,_ -> [||]
                            | true,(version,_) ->
                                [| for owner,p in parsers do
                                       if p.PageId=page && p.PointId=point && compatible version p.MinVersion p.MaxVersion then
                                           yield owner,p |]
                    interface IMeterProtocolRegistry with
                        member _.Publish point =
                            publish point
                            meterKeys.Add((point.PageId,point.PointId)) |> ignore
                        member _.Register p =
                            if String.IsNullOrWhiteSpace p.Id || meterProtocols.Exists(fun (_,other) -> other.Id=p.Id) || meters.Exists(fun other -> other.Id=p.Id) then
                                invalidOp $"电表协议标识无效或重复：{p.Id}"
                            meters.Add p
                        member _.Available(page,point) =
                            Threading.Volatile.Read(&availableMeters) |> Array.filter (fun p -> p.PageId=page && p.PointId=point)
                    interface IProtocolRegistry with
                        member _.Publish point = publish point
                        member _.Register p =
                            if String.IsNullOrWhiteSpace p.Id || protocols.Exists(fun (_,other) -> other.Id=p.Id) || offered.Exists(fun other -> other.Id=p.Id) then
                                invalidOp $"模拟协议标识无效或重复：{p.Id}"
                            offered.Add p
                        member _.Owner protocolId =
                            protocols |> Seq.tryPick (fun (owner,p) -> if p.Id=protocolId then Some owner else None)
                        member _.Available(page,point) =
                            match protocolPoints.TryGetValue((page,point)) with
                            | _ when meterPoints.Contains((page,point)) -> [||]
                            | false,_ -> [||]
                            | true,(_,target) ->
                                [| for _,p in protocols do
                                       if p.PageId=page && p.PointId=point && compatible target.Version p.MinVersion p.MaxVersion then yield p |]
                    interface IPageDocumentation with
                        member _.Describe(pageId, description) = documentation[pageId] <- description
                }
                let owners = Seq.append (declared |> Seq.map _.PageId) (tabDeclarations.Values |> Seq.map _.PageId)
                let owners = Seq.append owners (parserDeclarations.Keys |> Seq.map fst)
                for pageId in Seq.append owners (providers |> Seq.map _.PageId) do
                    if additions |> Seq.exists (fun page -> page.Id = pageId) |> not then
                        invalidOp $"扩展点缺少所属页面：{pageId}"
                let starting = Task.Run(fun () ->
                    let handle = root.Plugin(Action<Context>(fun ctx ->
                        ctx.Effect(Func<obj>(fun () -> box (Action release)), plugin.Id) |> ignore))
                    handle.Await().GetAwaiter().GetResult() |> ignore
                    handle)
                let handle = starting.GetAwaiter().GetResult()
                for page in additions do
                    pages.Add(page.Id, page)
                    match documentation.TryGetValue page.Id with
                    | true, description when not (String.IsNullOrWhiteSpace description) -> descriptions[page.Id] <- description
                    | _ -> ()
                for point in declared do points.Add((point.PageId, point.PointId), point)
                for action in actions do extensions.Add(id, action)
                for tab in tabs do dllTabs.Add(id, tab)
                for KeyValue(key, point) in tabDeclarations do tabPoints.Add(key, point)
                for p in providers do protocolPoints.Add((p.PageId,p.PointId),(id,p))
                for KeyValue(key,point) in parserDeclarations do parserPoints.Add(key,point)
                for p in readers do parsers.Add(id,p)
                meterPoints.UnionWith meterKeys
                for p in meters do meterProtocols.Add(id,p)
                refreshMeters()
                for p in offered do protocols.Add(id,p)
                monitor |> Option.iter (fun session -> monitors.Add(id, session))
                resources.Push { new IDisposable with
                                    member _.Dispose() =
                                        parsers.RemoveAll(fun (owner,_) -> owner=id) |> ignore
                                        for key in parserDeclarations.Keys do parserPoints.Remove key |> ignore
                                        protocols.RemoveAll(fun (owner,_) -> owner=id) |> ignore
                                        meterProtocols.RemoveAll(fun (owner,_) -> owner=id) |> ignore
                                        meterPoints.ExceptWith meterKeys
                                        refreshMeters()
                                        for p in providers do protocolPoints.Remove((p.PageId,p.PointId)) |> ignore
                                        monitors.Remove id |> ignore
                                        dllTabs.RemoveAll(fun (owner, _) -> owner = id) |> ignore
                                        for key in tabDeclarations.Keys do tabPoints.Remove key |> ignore
                                        for point in declared do points.Remove((point.PageId, point.PointId)) |> ignore
                                        extensions.RemoveAll(fun (owner, _) -> owner = id) |> ignore
                                        for page in additions do
                                            pages.Remove page.Id |> ignore
                                            descriptions.Remove page.Id |> ignore }
                active.Add(id, handle)
                relations[id] <-
                    [for page in additions -> page.Id],
                    [for p in offered -> p.PageId,p.Title + "（模拟协议）"
                     for p in readers do
                         if not (additions.Exists(fun page -> page.Id=p.PageId)) then
                             yield p.PageId,p.Title + "（协议解析器）"
                     for p in meters -> p.PageId,p.Title + "（电表协议）"
                     for tab in tabs -> tab.PageId, tab.Title + "（页签）"
                     for action in actions -> action.PageId, action.Title + "（菜单）"]
                failures.Remove id |> ignore
            with e ->
                failures[id] <- e.GetBaseException().Message
                release()
                reraise()
            if offered.Count > 0 || meters.Count > 0 then
                for _,point in protocolPoints.Values do point.Changed()
            if readers.Count>0 then notifyParsers()
            if tabs.Count > 0 then tabsChanged.Trigger()

    member this.Add(plugin: Plugin) =
        if plugins |> Seq.exists (fun p -> p.Id = plugin.Id) then invalidOp $"插件标识重复：{plugin.Id}"
        plugins.Add plugin
        if plugin.Core then this.Enable plugin.Id

    member private _.DeviceScopes id = [
        for provider,point in protocolPoints.Values do
            if provider=id then yield point,None
            elif meterPoints.Contains((point.PageId,point.PointId)) then
                for owner,p in meterProtocols do
                    if owner=id && p.PageId=point.PageId && p.PointId=point.PointId && compatible point.Version p.MinVersion p.MaxVersion then
                        yield point,Some p.Id
            else
                for owner,p in protocols do
                    if owner=id && p.PageId=point.PageId && p.PointId=point.PointId then
                        yield point,Some p.Id
    ]

    member this.AffectedDevices id =
        [| for point,scope in this.DeviceScopes id do yield! point.Affected scope |] |> Array.distinct

    member this.StopDevices id = task {
        for point,scope in this.DeviceScopes id do
            if (point.Affected scope).Length>0 then do! point.StopDevices scope
    }

    member this.Disable(id) =
        if (this.AffectedDevices id).Length>0 then invalidOp "请先关闭受影响的模拟设备"
        if this.Monitor id |> Option.bind (fun session -> session.Target()) |> Option.isSome then
            invalidOp "请先结束监控会话"
        if plugins |> Seq.exists (fun p -> p.Id = id && p.Core) then invalidOp "核心插件必须保持启用"
        match active.TryGetValue id with
        | true, handle ->
            if parsers.RemoveAll(fun (owner,_) -> owner=id)>0 then notifyParsers()
            let removed = protocols.RemoveAll(fun (owner,_) -> owner=id)
            let removedMeters = meterProtocols.RemoveAll(fun (owner,_) -> owner=id)
            if removedMeters>0 then refreshMeters()
            if removed>0 || removedMeters>0 then
                for _,point in protocolPoints.Values do point.Changed()
            let hadTabs = dllTabs.Exists(fun (owner, _) -> owner = id)
            Task.Run(fun () -> handle.DisposeAsync().AsTask()).GetAwaiter().GetResult()
            active.Remove id |> ignore
            if hadTabs then tabsChanged.Trigger()
        | _ -> ()

    member this.Remove(id) =
        let plugin = plugins |> Seq.find (fun p -> p.Id = id)
        this.Disable id
        plugins.Remove plugin |> ignore
        relations.Remove id |> ignore
        failures.Remove id |> ignore

    interface IDisposable with
        member _.Dispose() =
            for handle in active.Values |> Seq.toArray |> Array.rev do Task.Run(fun () -> handle.DisposeAsync().AsTask()).GetAwaiter().GetResult()
            active.Clear()
