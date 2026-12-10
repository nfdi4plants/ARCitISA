module Main.Bindings.Filesystem

open Fable.Core

[<JS.PojoAttribute>]
type MkdirOptions(?recursive: bool) =
    member val recursive: bool option = recursive with get, set

[<JS.PojoAttribute>]
type RmOptions(?recursive: bool, ?force: bool, ?maxRetries: int, ?retryDelay: int) =
    member val recursive: bool option = recursive with get, set
    member val force: bool option = force with get, set
    member val maxRetries: int option = maxRetries with get, set
    member val retryDelay: int option = retryDelay with get, set

[<JS.PojoAttribute>]
type ReaddirOptions(?withFileTypes: bool) =
    member val withFileTypes: bool option = withFileTypes with get, set

[<StringEnum(CaseRules.LowerFirst)>]
type TextEncoding = | Utf8

[<StringEnum>]
type WriteFileFlag = | [<CompiledName("wx")>] ExclusiveCreate

[<JS.PojoAttribute>]
type WriteFileOptions(?encoding: TextEncoding, ?flag: WriteFileFlag) =
    member val encoding: TextEncoding option = encoding with get, set
    member val flag: WriteFileFlag option = flag with get, set

type Stats =
    abstract member isDirectory: unit -> bool
    abstract member isFile: unit -> bool
    abstract member isSymbolicLink: unit -> bool
    abstract member size: float
    abstract member mtimeMs: float
    abstract member mode: int

type Dirent =
    abstract member name: string
    abstract member isDirectory: unit -> bool
    abstract member isFile: unit -> bool
    abstract member isSymbolicLink: unit -> bool

/// Returns the Node.js system error code of a filesystem failure, such as ENOENT.
[<Emit("(typeof $0?.code === 'string' ? $0.code : undefined)")>]
let tryGetNodeErrorCode (error: exn) : string option = jsNative

/// Returns the path a Node.js system error refers to, when it carries one.
[<Emit("(typeof $0?.path === 'string' ? $0.path : undefined)")>]
let tryGetNodeErrorPath (error: exn) : string option = jsNative

/// True for ENOENT, and for ENOTDIR, which Node reports when a folder in the path, or the folder a readdir lists,
/// is now a file. The callers treat both as a path that is gone.
let isMissingPathError (error: exn) : bool =
    match tryGetNodeErrorCode error with
    | Some "ENOENT"
    | Some "ENOTDIR" -> true
    | _ -> false

[<Import("mkdirSync", "fs")>]
let mkdirSync (path: string) (options: MkdirOptions) : unit = jsNative

[<Import("existsSync", "fs")>]
let existsSync (path: string) : bool = jsNative

[<Import("readFileSync", "fs")>]
let readFileSync (path: string) (encoding: TextEncoding) : string = jsNative

[<Import("writeFileSync", "fs")>]
let writeFileSync (path: string) (content: string) (encoding: TextEncoding) : unit = jsNative

[<Import("renameSync", "fs")>]
let renameSync (oldPath: string) (newPath: string) : unit = jsNative

[<Import("unlinkSync", "fs")>]
let unlinkSync (path: string) : unit = jsNative

[<Import("rmSync", "fs")>]
let rmSync (path: string) (options: RmOptions) : unit = jsNative

[<Import("readdirSync", "fs")>]
let readdirSync (path: string) : string array = jsNative

[<Import("mkdir", "fs/promises")>]
let mkdirAsync (path: string) (options: MkdirOptions) : JS.Promise<obj> = jsNative

[<Import("readFile", "fs/promises")>]
let readFileAsync (path: string) (encoding: TextEncoding) : JS.Promise<string> = jsNative

[<Import("readFile", "fs/promises")>]
let readFileBufferAsync (path: string) : JS.Promise<obj> = jsNative

[<Emit("$0.toString('base64')")>]
let bufferToBase64 (buffer: obj) : string = jsNative

let readFileBase64Async (path: string) : JS.Promise<string> =
    readFileBufferAsync path |> Promise.map bufferToBase64

[<Import("writeFile", "fs/promises")>]
let writeFileAsync (path: string) (content: string) (encoding: TextEncoding) : JS.Promise<unit> = jsNative

[<Import("writeFile", "fs/promises")>]
let writeTextFileWithOptionsAsync (path: string) (content: string) (options: WriteFileOptions) : JS.Promise<unit> =
    jsNative

[<Import("writeFile", "fs/promises")>]
let writeBinaryFileWithOptionsAsync (path: string) (content: byte[]) (options: WriteFileOptions) : JS.Promise<unit> =
    jsNative

let private createFileExclusiveAsync (writeFile: unit -> JS.Promise<unit>) : JS.Promise<bool> = promise {
    try
        do! writeFile ()
        return true
    with error ->
        match tryGetNodeErrorCode error with
        | Some "EEXIST" -> return false
        | _ -> return raise error
}

/// Creates a UTF-8 file atomically, returning false when another file already owns the path.
let createTextFileExclusiveAsync (path: string) (content: string) : JS.Promise<bool> =
    createFileExclusiveAsync (fun () ->
        writeTextFileWithOptionsAsync
            path
            content
            (WriteFileOptions(encoding = TextEncoding.Utf8, flag = WriteFileFlag.ExclusiveCreate))
    )

/// Creates a binary file atomically, returning false when another file already owns the path.
let createBinaryFileExclusiveAsync (path: string) (content: byte[]) : JS.Promise<bool> =
    createFileExclusiveAsync (fun () ->
        writeBinaryFileWithOptionsAsync path content (WriteFileOptions(flag = WriteFileFlag.ExclusiveCreate))
    )

[<Import("rename", "fs/promises")>]
let renameAsync (oldPath: string) (newPath: string) : JS.Promise<unit> = jsNative

[<Import("rm", "fs/promises")>]
let rmAsync (path: string) (options: RmOptions) : JS.Promise<unit> = jsNative

[<Import("copyFile", "fs/promises")>]
let copyFileAsync (sourcePath: string) (targetPath: string) (mode: int) : JS.Promise<unit> = jsNative

[<Import("constants", "fs")>]
let private fileSystemConstants: {| COPYFILE_EXCL: int |} = jsNative

let copyFileExclusiveFlag = fileSystemConstants.COPYFILE_EXCL

[<Import("link", "fs/promises")>]
let linkAsync (existingPath: string) (newPath: string) : JS.Promise<unit> = jsNative

[<Import("stat", "fs/promises")>]
let statAsync (path: string) : JS.Promise<Stats> = jsNative

[<Import("lstat", "fs/promises")>]
let lstatAsync (path: string) : JS.Promise<Stats> = jsNative

[<Import("realpath", "fs/promises")>]
let realpathAsync (path: string) : JS.Promise<string> = jsNative

[<JS.PojoAttribute>]
type LstatBigintOptions(bigint: bool) =
    member val bigint: bool = bigint with get, set

/// Stats read with `bigint: true`, so inode numbers above 2^53 stay exact.
type BigIntStats =
    abstract member dev: bigint
    abstract member ino: bigint

[<Import("lstat", "fs/promises")>]
let lstatBigintAsync (path: string) (options: LstatBigintOptions) : JS.Promise<BigIntStats> = jsNative

[<Import("readdir", "fs/promises")>]
let readdirAsync (path: string) : JS.Promise<string[]> = jsNative

[<Import("readdir", "fs/promises")>]
let readdirWithTypesAsync (path: string) (options: ReaddirOptions) : JS.Promise<Dirent[]> = jsNative

type ReadResult =
    abstract member bytesRead: int
    abstract member buffer: byte[]

/// A Node.js readable stream. The binding only needs to destroy it and hand it to Readable.toWeb.
type NodeReadStream =
    abstract member destroy: unit -> unit

type FileHandle =
    abstract member close: unit -> JS.Promise<unit>
    abstract member read: buffer: byte[] * offset: int * length: int * position: int -> JS.Promise<ReadResult>
    abstract member readFile: unit -> JS.Promise<byte[]>
    abstract member writeFile: byte[] -> JS.Promise<unit>
    abstract member stat: unit -> JS.Promise<Stats>
    abstract member chmod: int -> JS.Promise<unit>
    abstract member sync: unit -> JS.Promise<unit>

    /// Streams the bytes from start to end (both inclusive). With autoClose the handle closes when the stream ends.
    abstract member createReadStream:
        options:
            {|
                start: float
                ``end``: float
                autoClose: bool
            |} ->
            NodeReadStream

[<Import("open", "fs/promises")>]
let openAsync (path: string) (flags: string) : JS.Promise<FileHandle> = jsNative

[<Import("open", "fs/promises")>]
let openWithModeAsync (path: string) (flags: string) (mode: int) : JS.Promise<FileHandle> = jsNative

[<Emit("Buffer.alloc($0)")>]
let allocBuffer (length: int) : byte[] = jsNative

[<Emit("Buffer.from($0, $1)")>]
let bufferFromString (text: string) (encoding: string) : byte[] = jsNative

[<Emit("Buffer.concat($0)")>]
let bufferConcat (parts: byte[][]) : byte[] = jsNative

/// Swaps the byte order of every 16-bit unit. The input buffer stays unchanged.
[<Emit("Buffer.from($0).swap16()")>]
let bufferSwap16 (buffer: byte[]) : byte[] = jsNative

[<Emit("(() => { try { return new TextDecoder($3, { fatal: true, ignoreBOM: true }).decode($0.subarray($1, $1 + $2)) } catch { return undefined } })()")>]
let tryDecodeFatal (buffer: byte[]) (offset: int) (length: int) (label: string) : string option = jsNative

[<Emit("new TextDecoder($3, { ignoreBOM: true }).decode($0.subarray($1, $1 + $2))")>]
let decodeLenient (buffer: byte[]) (offset: int) (length: int) (label: string) : string = jsNative

type private ReadableClass =
    abstract member toWeb: NodeReadStream -> obj

[<Import("Readable", "node:stream")>]
let private readableClass: ReadableClass = jsNative

/// Converts a Node.js readable stream into a web ReadableStream, the body type of a fetch Response.
let readableToWeb (stream: NodeReadStream) : obj = readableClass.toWeb stream
