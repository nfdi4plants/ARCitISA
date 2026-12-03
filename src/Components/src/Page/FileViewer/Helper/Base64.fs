module Arcitisa.Components.Page.FileViewer.Helper.Base64

/// Returns the decoded size of padded base64 content without decoding it, so a large file is not decoded just for
/// its size. It does not throw on content that is not base64.
let byteLength (base64Content: string) : int =
    let padding =
        if base64Content.EndsWith "==" then 2
        elif base64Content.EndsWith "=" then 1
        else 0

    max 0 ((base64Content.Length / 4) * 3 - padding)
