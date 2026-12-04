/// Console logging and failure helpers that tag each message with the window id.
module Main.Helper.WindowLog

let arcitisalogfn id fmt =
    Printf.kprintf (fun s -> Browser.Dom.console.log ("[ARCitISA-" + string id + "] " + s)) fmt

let arcitisafailfn id fmt =
    Printf.kprintf (fun s -> failwith ("[ARCitISA-" + string id + "] " + s)) fmt
