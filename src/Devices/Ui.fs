namespace MyDebugTools.Devices

open System
open System.IO
open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.VirtualDom
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Avalonia.Platform.Storage
open MyDebugTools.Contracts

module Ui =
    let title text =
        TextBlock.create [TextBlock.text text; TextBlock.fontSize 18.; TextBlock.fontWeight FontWeight.SemiBold]
        |> VirtualDom.create
    let button text action =
        let b = Button(Content=text)
        b.Click.Add(fun _ -> action())
        b
    let stack (xs: Control list) =
        let panel = StackPanel(Spacing=8.)
        for x in xs do panel.Children.Add x
        panel
    let row (xs: Control list) =
        let panel = WrapPanel()
        for x in xs do
            x.Margin <- Thickness(0.,0.,10.,6.)
            panel.Children.Add x
        panel
    let field label value changed =
        let edit = TextBox(Text=value, Width=148.)
        AutomationProperties.SetName(edit,label)
        edit.TextChanged.Add(fun _ -> changed (string edit.Text))
        stack [TextBlock(Text=label); edit]
    let dock (top: Control) (content: Control) =
        let panel = DockPanel()
        DockPanel.SetDock(top,Dock.Top)
        panel.Children.Add top
        panel.Children.Add content
        panel

    let saveFile (owner: Control) name content report = task {
        try
            let! file = (TopLevel.GetTopLevel owner).StorageProvider.SaveFilePickerAsync(FilePickerSaveOptions(SuggestedFileName=name))
            if not (isNull file) then
                use! stream = file.OpenWriteAsync()
                stream.SetLength 0L
                use writer = new StreamWriter(stream)
                writer.Write(content():string)
                writer.Flush()
                report ("已导出 " + file.Name)
        with e -> report e.Message
    }
