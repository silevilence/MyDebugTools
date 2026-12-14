namespace MyDebugTools.Devices.Modbus

open System
open System.Globalization
open Avalonia
open Avalonia.Controls
open Avalonia.Media
open MyDebugTools.Contracts

/// A reading holds its last value until a write. Interpolation would invent readings.
type Trend() =
    let host = Border(MinHeight=96.,CornerRadius=CornerRadius(6.),Background=SolidColorBrush(Color.Parse "#122431"))
    let ink = SolidColorBrush(Color.Parse "#54DEBF")
    let muted = SolidColorBrush(Color.Parse "#ACC1D1")
    let grid = Pen(SolidColorBrush(Color.Parse "#304552"),1.)
    let trace = Pen(ink,2.)
    let mutable points : (int64*float) array = [||]
    let mutable span = 60000L
    let mutable target : Target option = None
    let render (ctx:DrawingContext) =
        let bit = target |> Option.exists (fun t -> t.Area<=2)
        let format = target |> Option.map _.Format |> Option.defaultValue 5
        let right = host.Bounds.Width-14.
        let left = if bit || format<3 then 55. elif format=5 then 108. else 82.
        let top,bottom = 15.,host.Bounds.Height-29.
        if points.Length>=2 && right>left+40. then
            let finite = points |> Array.filter (snd >> Double.IsFinite)
            let low,high =
                if Array.isEmpty finite then 0.,1.
                else finite |> Array.minBy snd |> snd, finite |> Array.maxBy snd |> snd
            let fractional = not bit && format=5
            let lo,hi =
                if bit then 0.,1.
                elif low<>high then low,high
                elif fractional then
                    let pad = if low=0. then 1. else abs low*0.05
                    low-pad,high+pad
                else
                    let minValue,maxValue =
                        match format with
                        | 1 -> -32768.,32767.
                        | 4 -> -2147483648.,2147483647.
                        | 3 | 6 -> 0.,4294967295.
                        | _ -> 0.,65535.
                    max minValue (low-1.),min maxValue (high+1.)
            let now = fst (Array.last points)
            let x t = right - (right-left) * float (now-t) / float span
            let y v = bottom - (bottom-top) * float (v-lo) / float (hi-lo)
            let label (s:string) px py align =
                let text = FormattedText(s,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,Typeface.Default,11.,muted)
                ctx.DrawText(text,Point(px-align*text.Width,py-text.Height*0.5))
            let line pen x1 y1 x2 y2 = ctx.DrawLine(pen,Point(x1,y1),Point(x2,y2))
            let middle = (lo+hi)/2.
            let ticksY = if fractional then [lo;middle;hi] else [lo;Math.Floor middle;hi]
            for n in ticksY |> List.distinct do
                line grid left (y n) right (y n)
                let text =
                    if target.IsNone then n.ToString("G9",CultureInfo.InvariantCulture)
                    elif fractional && (not (Single.IsFinite (float32 n)) || (n<>0. && float32 n=0.0f)) then
                        n.ToString("G6",CultureInfo.InvariantCulture)
                    else RegisterValue.display target.Value n
                label text (left-7.) (y n) 1.
            let ticks = if right-left<300. then 2 else 4
            for tick in 0..ticks do
                let age = span*int64 (ticks-tick)/int64 ticks
                let px = x (now-age)
                line grid px top px bottom
                let stamp = if age=0L then "现在" else sprintf "−%g s" (float age/1000.)
                label stamp px (bottom+14.) (if age=0L then 1. else 0.5)
            let mutable lastX = x (fst points[0])
            let mutable lastY = y (snd points[0])
            for i in 1..points.Length-1 do
                let t,v = points[i]
                let nextX,nextY = x t,y v
                if Double.IsFinite lastY then
                    line trace lastX lastY nextX lastY
                    if Double.IsFinite nextY && nextY<>lastY then line trace nextX lastY nextX nextY
                lastX <- nextX
                lastY <- nextY
            if Double.IsFinite lastY then ctx.DrawEllipse(ink,null,Point(lastX,lastY),3.5,3.5)
    let surface = new DrawingSurface(render)
    do host.Child <- surface
    member _.Control = host
    member _.Plot(seconds,samples:(int64*float) array,?watch:Target) =
        // Grow the axis as history accumulates so a fresh session is readable immediately.
        let elapsed = fst (Array.last samples) - fst samples[0]
        let window = [4000L;8000L;20000L;40000L;60000L;120000L;240000L;300000L]
        span <- min (int64 seconds*1000L) (window |> List.find (fun ms -> ms>=elapsed))
        target <- watch
        points <- samples
        surface.InvalidateVisual()
