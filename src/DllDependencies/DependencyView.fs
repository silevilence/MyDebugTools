namespace MyDebugTools.DllDependencies

open System
open System.Collections.Generic
open System.IO
open MyDebugTools.DllDebugger

type internal DependencyView(analysis: DependencyAnalysis, showSystem: bool) =
    let hidden = HashSet<DependencyModule>()
    do
        if not showSystem then
            for folder in [ Environment.SpecialFolder.System; Environment.SpecialFolder.SystemX86 ] do
                let directory = Environment.GetFolderPath folder
                if directory <> "" then
                    let prefix = Path.TrimEndingDirectorySeparator(directory) + string Path.DirectorySeparatorChar
                    for m in analysis.Modules do
                        if m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                            hidden.Add m |> ignore

    member _.Root = analysis.Root
    member _.Imports(m: DependencyModule) =
        if hidden.Count = 0 then m.Imports
        else m.Imports |> Seq.filter (fun edge -> not (hidden.Contains edge.Target)) |> Seq.toArray :> IReadOnlyList<_>
