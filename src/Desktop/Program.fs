module MyDebugTools.Desktop.Program

open System
open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Themes.Fluent
open Avalonia.Markup.Xaml.Styling

type App() =
    inherit Application()
    override this.Initialize() =
        this.Styles.Add(FluentTheme())
        this.Styles.Add(Dock.Avalonia.Themes.Fluent.DockFluentTheme())
        this.Styles.Add(StyleInclude(Uri("avares://MyDebugTools/"), Source = Uri("avares://MyDebugTools/WorkspaceStyles.axaml")))
    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as lifetime ->
            lifetime.ShutdownMode <- Avalonia.Controls.ShutdownMode.OnMainWindowClose
            lifetime.MainWindow <- Shell.MainWindow(ThemeSettings(this))
        | _ -> ()
        base.OnFrameworkInitializationCompleted()

[<EntryPoint; STAThread>]
let main args =
    AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args)
