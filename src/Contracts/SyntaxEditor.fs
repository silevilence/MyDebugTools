namespace MyDebugTools.Contracts

open System
open Avalonia.Automation.Peers
open Avalonia.Automation.Provider
open Avalonia.Controls
open Avalonia.Media
open Avalonia.Styling
open Avalonia.Markup.Xaml.Styling
open AvaloniaEdit
open AvaloniaEdit.Highlighting

// Avalonia caches styled control types. Keep the editor and its accessibility peer
// in the shared UI assembly so a plugin can unload after it has displayed code.
type private EditorPeer(editor: TextEditor) =
    inherit ControlAutomationPeer(editor)
    override _.GetAutomationControlTypeCore() = AutomationControlType.Edit
    interface IValueProvider with
        member _.IsReadOnly = editor.IsReadOnly
        member _.Value = editor.Text
        member _.SetValue(value) =
            if editor.IsReadOnly then invalidOp "只读编辑器"
            editor.Text <- value

// The built-in JSON and XML highlighters use black punctuation and dark
// colors intended for a white background. Keep their shared definitions intact.
type private ThemedColorizer(definition: IHighlightingDefinition, dark: unit -> bool) =
    inherit HighlightingColorizer(definition)
    let field = SolidColorBrush(Color.Parse "#93C5FD")
    let literal = SolidColorBrush(Color.Parse "#86E1BE")
    let number = SolidColorBrush(Color.Parse "#FFCA85")
    let keyword = SolidColorBrush(Color.Parse "#DBB6FF")
    override this.ApplyColorToElement(element, color) =
        base.ApplyColorToElement(element, color)
        if dark() then
            let brush: IBrush =
                match color.Name with
                | "FieldName" | "XmlTag" -> field
                | "String" | "AttributeValue" | "Comment" -> literal
                | "Number" | "AttributeName" -> number
                | "Punctuation" -> Brushes.WhiteSmoke
                | _ -> keyword
            element.TextRunProperties.SetForegroundBrush brush

type SyntaxEditor() as editor =
    inherit TextEditor(ShowLineNumbers = true, WordWrap = true, MinHeight = 110., MaxHeight = 400.)
    let dark () = editor.ActualThemeVariant = ThemeVariant.Dark
    let refresh () =
        editor.Foreground <- if dark() then Brushes.WhiteSmoke else Brushes.Black
        editor.TextArea.TextView.Redraw()
    do
        editor.ActualThemeVariantChanged.Add(fun _ -> refresh())
        refresh()
        let style = Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml")
        editor.Styles.Add(StyleInclude(style, Source = style))
    override _.CreateColorizer(definition) = ThemedColorizer(definition, dark)
    override _.StyleKeyOverride = typeof<TextEditor>
    override _.OnCreateAutomationPeer() = EditorPeer(editor)
    member _.SetLanguage(extension: string) =
        editor.SyntaxHighlighting <-
            if extension = "" then null else HighlightingManager.Instance.GetDefinitionByExtension(extension)
