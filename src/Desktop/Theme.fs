namespace MyDebugTools.Desktop

open System
open System.IO
open Avalonia
open Avalonia.Platform
open Avalonia.Styling
open Microsoft.Win32

type ThemeMode = FollowSystem | Light | Dark

type ThemeSettings(app: Application) =
    let directory = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "MyDebugTools")
    let file = Path.Combine(directory, "theme.txt")
    let mutable selected =
        try
            match File.ReadAllText(file).Trim() with
            | "light" -> Light
            | "dark" -> Dark
            | _ -> FollowSystem
        with
        | :? IOException | :? UnauthorizedAccessException -> FollowSystem

    let systemTheme () =
        // In remote Windows sessions the platform cache can lag behind the app preference.
        match Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", null) with
        | :? int as light -> if light = 0 then ThemeVariant.Dark else ThemeVariant.Light
        | _ -> ThemeVariant.Default

    let mutable highContrast = false
    let apply () =
        app.RequestedThemeVariant <-
            match selected with
            | _ when highContrast -> ThemeVariant.Default
            | FollowSystem -> systemTheme()
            | Light -> ThemeVariant.Light
            | Dark -> ThemeVariant.Dark

    do
        match app.PlatformSettings with
        | null -> apply()
        | settings ->
            let update (colors: PlatformColorValues) =
                highContrast <- colors.ContrastPreference = ColorContrastPreference.High
                apply()
            update (settings.GetColorValues())
            settings.ColorValuesChanged.Add(update)

    member _.Selected = selected

    member _.Select mode =
        selected <- mode
        apply()
        try
            Directory.CreateDirectory directory |> ignore
            File.WriteAllText(file, match mode with FollowSystem -> "system" | Light -> "light" | Dark -> "dark")
            if highContrast then Some "主题已保存，关闭系统高对比度后生效。" else None
        with
        | :? IOException | :? UnauthorizedAccessException as e -> Some $"无法保存主题偏好 · {e.Message}"
