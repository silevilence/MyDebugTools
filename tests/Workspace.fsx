// dotnet fsi --gui- --lib:artifacts/publish tests/Workspace.fsx
#r "Avalonia.Base.dll"
#r "Avalonia.Controls.dll"
#r "Avalonia.Desktop.dll"
#r "Dock.Model.dll"
#r "Dock.Model.Avalonia.dll"
#r "Dock.Avalonia.dll"
#r "MyDebugTools.dll"

open System
open System.IO
open System.Threading
open System.Text.Json
open Avalonia
open Avalonia.Controls
open MyDebugTools.Desktop

let check () =
    AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting() |> ignore
    let work = Directory.CreateTempSubdirectory("MyDebugTools-layout-")
    Environment.SetEnvironmentVariable("LOCALAPPDATA", work.FullName)
    let window = Window()
    let file = Path.Combine(work.FullName, "MyDebugTools", "layout.json")
    let mutable ws = Workspace(window, [||])
    let show id = ws.Show(id, id, Border())
    let snapshot () =
        ws.Save([||], "other")
        JsonSerializer.Deserialize<SavedWorkspace>(File.ReadAllText file)
    let rec groups (pane: SavedPane) = seq {
        if pane.Kind = "tabs" then yield pane
        for child in pane.Children do yield! groups child
    }
    let expectSingle ids =
        let saved = snapshot()
        let tabs = groups saved.Layout |> Seq.exactlyOne
        let actual = tabs.Children |> Array.map _.Id |> Set.ofArray
        if actual <> Set.ofList ids || File.ReadAllText(file).Contains("divider") then
            failwithf "Empty pane or wrong tabs: %A" saved.Layout
    let restart () =
        ws.Close()
        ws <- Workspace(window, [||])
        ws.Restore(ignore, fun id -> Some (id, Border() :> Control)) |> ignore
    try
        for side in ["Right"; "Left"; "Top"; "Bottom"] do
            show "original"
            show "other"
            ws.Move("other", side)
            let split = snapshot()
            if groups split.Layout |> Seq.length <> 2 then failwith "Missing split"
            ws.Move("original", "隐藏")
            expectSingle ["other"]
            restart()
            expectSingle ["other"]
            show "original"
            expectSingle ["other"; "original"]
            ws.Move("original", side)
            ws.Remove "original"
            expectSingle ["other"]
            ws.Forget "original"
            // Older builds serialized the empty original group along with its divider.
            let rec removeOriginal (p: SavedPane) =
                if p.Kind = "tabs" && p.Active = "original" then { p with Children = [||]; Active = "" }
                else { p with Children = Array.map removeOriginal p.Children }
            File.WriteAllText(file, JsonSerializer.Serialize { split with Layout = removeOriginal split.Layout })
            restart()
            expectSingle ["other"]
        ws.Move("other", "隐藏")
        expectSingle []
        show "new"
        expectSingle ["new"]
        printfn "PASS all split directions, close, plugin removal, reopen, restart and legacy empty panes"
    finally
        ws.Close()
        window.Close()
        work.Delete(true)

let mutable failure: exn option = None
let thread = Thread(ThreadStart(fun () -> try check() with e -> failure <- Some e))
thread.SetApartmentState(ApartmentState.STA)
thread.Start()
if not (thread.Join(TimeSpan.FromSeconds 20.)) then Environment.Exit(2)
failure |> Option.iter raise
