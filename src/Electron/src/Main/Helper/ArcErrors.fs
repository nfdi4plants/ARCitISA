/// Errors that the vault code shares across modules.
module Main.Helper.ArcErrors

let arcNotOpenError () =
    exn "No ARC is open. Open an ARC and try again."
