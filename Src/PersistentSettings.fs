namespace Fittings

open System
open System.Globalization
open System.Text

/// A class to save window size, layout and position, or any arbitrary string-string key-value pairs.
/// This class is useful when app.config does not work in a hosted context.
/// Keys may not contain the separator character, Values and keys may not contain a new line character.
/// Comments are not allowed.
/// Whitespace around keys and values will be trimmed off.
/// Any errors are reported to the provided logging functions.
type PersistentSettings (settingsFile:IO.FileInfo, separator:char, errorLogger:string->unit) =

    let  sep  = separator // key value separator
    let settingsDict = new Collections.Concurrent.ConcurrentDictionary<string,string>()

    let reloaded = new Event<string[]>()

    // The text of the file as this class read or saved it the last time, and the one before.
    // So that Reload() can ignore the file changes of its own saving.
    // The one before is needed because the text is taken a moment before it is written to the file.
    // Only accessed with a lock on settingsDict, the same lock the writer uses.
    let mutable knownText : string = null
    let mutable prevKnownText : string = null

    let writer =
        if not settingsFile.Directory.Exists then
            IO.Directory.CreateDirectory(settingsFile.DirectoryName)  |> ignore
        SaveReadWriter(settingsFile.FullName, settingsDict, errorLogger)

    /// Parses the text of a settings file into key-value pairs.
    let parse (text:string) =
        let d = Collections.Generic.Dictionary<string,string>()
        for ln in text.Split([|"\r\n"; "\n"; "\r"|], StringSplitOptions.None) do
            if not <| String.IsNullOrWhiteSpace ln then // ignore empty lines
                match ln.IndexOf(sep) with
                | -1 -> errorLogger (sprintf "Bad line in settings file: '%s'" ln)
                | i ->
                    let k = ln.Substring(0,i).Trim()
                    let v = ln.Substring(i+1).Trim() // + 1 to skip sep, empty if the line ends with sep
                    d.[k] <- v // TODO allow for comments? tricky because comments need to be saved back too
        d

    do
        match writer.CreateFileIfMissing("") with
        | Failed -> () //errors get logged to errorLogger function
        | Created -> knownText <- "" //for case when Settings file is not found. (This is expected on first use of the App.)"
        | ExitedAlready ->
            match writer.ReadAllText() with
            |None -> () //errors get logged
            |Some text ->
                knownText <- text
                for KeyValue(k,v) in parse text do
                    settingsDict.[k] <- v



    let settingsAsString () =
        let sb = StringBuilder()
        for KeyValue(k,v) in settingsDict |> Seq.sortBy (fun (KeyValue(k,_)) -> k) do // sorted for better debugging
            sb.Append(k).Append(sep).AppendLine(v) |> ignore
        let text = sb.ToString()
        lock settingsDict (fun () -> // this function is only called right before the text is written to the file
            if text <> knownText then
                prevKnownText <- knownText
                knownText <- text
            )
        text

    let tryGet k =
         match settingsDict.TryGetValue k with
         |true, v  ->  Some v
         |false, _ ->  None

    let pFloat(s:string) = match Double.TryParse(s)  with (true, v) -> Some v |(false,_) -> None
    let pInt  (s:string) = match Int32.TryParse(s)   with (true, v) -> Some v |(false,_) -> None
    let pBool (s:string) = match Boolean.TryParse(s) with (true, v) -> Some v |(false,_) -> None

    let getFloat key def  = tryGet key |> Option.bind pFloat |> Option.defaultValue def
    let getInt key def    = tryGet key |> Option.bind pInt   |> Option.defaultValue def
    let getBool key def   = tryGet key |> Option.bind pBool  |> Option.defaultValue def


    /// Create a class to save window size, layout and position, or any arbitrary string-string key value pairs.
    /// This class is useful when app.config does not work in a hosted context.
    /// Keys may not contain the separator character '=' , Values and keys may not contain a new line character.
    /// Comments are not allowed.
    /// Whitespace around keys and values will be trimmed off.
    /// Any errors are reported to the provided logging functions.
    new (settingsFile:IO.FileInfo, errorLogger:string->unit) =
        PersistentSettings (settingsFile, '=', errorLogger)


    /// Save setting with a delay.
    /// Delayed because the OnMaximize of window event triggers first location changed and then state changed,
    /// State change event should still be able to Get previous size and location that is not saved yet.
    /// Call Save() afterwards.
    member this.SetDelayed (k, v, delay:int)=
        async{
            do! Async.Sleep(delay)
            settingsDict.[k] <- v
            this.SaveWithDelay()
        } |> Async.Start

    /// Add string value to the Concurrent settings Dictionary.
    /// Keys may not contain the separator character, Values and keys may not contain a new line character.
    /// If they do it will be replaced by empty string. And a message will be written to errorLogger.
    /// Comments care not allowed.
    /// Call this.Save() afterwards to write to file async with a bit of delay.
    member this.Set(key:string, value:string) :unit =
        let mutable k = key
        let mutable v = value
        if k.IndexOf(sep)  > -1 then k<-k.Replace(string sep," ") ; errorLogger(sprintf "separator in key:%s" key)
        if k.IndexOf('\r') > -1 then k<-k.Replace("\r"      ," ") ; errorLogger(sprintf "newline in key:%s" key)
        if k.IndexOf('\n') > -1 then k<-k.Replace("\n"      ," ") ; errorLogger(sprintf "newline in key:%s" key)
        if v.IndexOf('\r') > -1 then v<-v.Replace("\r"      ," ") ; errorLogger(sprintf "newline in value:%s" value)
        if v.IndexOf('\n') > -1 then v<-v.Replace("\n"      ," ") ; errorLogger(sprintf "newline in value:%s" value)
        settingsDict.[k] <- v
        this.SaveWithDelay()


    /// Write to Settings to  file in specified in constructor.
    /// Writes after a delay of 400 ms and only if there was no more recent call to Save.
    member this.SaveWithDelay() =
        writer.WriteIfLast (settingsAsString,  400)


    member this.SaveWithDelay(delay) =
        writer.WriteIfLast (settingsAsString,  delay)

    [<Obsolete("Use SaveWithDelay instead, it saves too and is more explicit")>]
    member this.Save() =
        writer.WriteIfLast (settingsAsString,  250)

    /// Using maximum digits of precision
    member this.SetFloatHighPrec (key, v:float) =
        this.Set (key, v.ToString("R", CultureInfo.InvariantCulture)) // R is slower but nicer than G17 formatter. InvariantCulture to not mess up , and .


    /// Using just one digit after zero for precision
    member this.SetFloat (key,v:float) =
        this.Set (key, v.ToString("0.#", CultureInfo.InvariantCulture)) // InvariantCulture to not mess up , and .

    /// Save float to dict after a delay.
    /// Using just one digit after zero for precision.
    /// A delay is useful e.g. because the OnMaximize of window event triggers first Location changed and then state changed,
    /// State change event should still be able to Get previous size and location that is not saved yet.
    member this.SetFloatDelayed (key, v:float, delay) =
        this.SetDelayed (key, v.ToString("0.#",CultureInfo.InvariantCulture), delay) // InvariantCulture to not mess up , and .

    member this.SetInt(key, v:int)  =
        this.Set(key, string v)

    member this.SetBool(key, v:bool) =
        this.Set(key, string v)


    /// Also saves the default value to the settings if not found.
    member this.GetFloat (key:string, def:float)  = tryGet key |> Option.bind pFloat |> Option.defaultWith ( fun () -> this.SetFloat(key, def); this.SaveWithDelay(); def)

    /// Also saves the default value to the settings if not found.
    member this.GetInt  (key:string, def:int)    = tryGet key |> Option.bind pInt    |> Option.defaultWith ( fun () -> this.SetInt(key, def); this.SaveWithDelay(); def)

    /// Also saves the default value to the settings if not found.
    member this.GetBool (key:string, def:bool)   = tryGet key |> Option.bind pBool   |> Option.defaultWith ( fun () -> this.SetBool(key, def); this.SaveWithDelay(); def)

    /// Also saves the default value to the settings if not found.
    member this.GetString (key:string, def:string) = tryGet key                      |> Option.defaultWith ( fun () -> this.Set(key, def); this.SaveWithDelay(); def)


    member this.TryGetString (key) = tryGet key
    member this.TryGetInt (key) = tryGet key |> Option.bind pInt
    member this.TryGetFloat (key) = tryGet key |> Option.bind pFloat
    member this.TryGetBool (key) = tryGet key |> Option.bind pBool


    /// Reads the settings file again, e.g. after it was edited in another program.
    /// The settings in the file replace all current settings. Settings that are not in the file anymore are removed.
    /// Settings that were set but not saved yet are lost.
    /// Does nothing if the file has the same text as the one this class read or saved the last time.
    /// So the file changes from its own saving are ignored.
    /// Returns the keys that were added, changed or removed, and raises the Reloaded event with them if there are any.
    /// Returns an empty array if the file does not exist or can not be read. Read errors are reported to the errorLogger.
    member this.Reload() : string[] =
        let changed =
            if not (IO.File.Exists settingsFile.FullName) then
                [||] // it gets created again on the next save
            else
                lock settingsDict (fun () -> // so that the writer can not save in between, it uses the same lock
                    match writer.ReadAllText() with
                    | None -> [||] // errors get logged
                    | Some text when text = knownText || text = prevKnownText -> [||] // our own saving, or no change
                    | Some text ->
                        knownText <- text
                        prevKnownText <- text // so that a later edit back to the previous text is not ignored
                        let fromFile = parse text
                        let changed = ResizeArray<string>()
                        for k in Seq.toArray settingsDict.Keys do
                            if not (fromFile.ContainsKey k) then
                                settingsDict.TryRemove k |> ignore
                                changed.Add k
                        for KeyValue(k,v) in fromFile do
                            match settingsDict.TryGetValue k with
                            | true, old when old = v -> ()
                            | _ ->
                                settingsDict.[k] <- v
                                changed.Add k
                        changed.ToArray()
                    )
        if changed.Length > 0 then
            reloaded.Trigger changed // outside of the lock
        changed

    /// Raised by Reload() when it added, changed or removed settings, with their keys.
    /// Raised on the thread that called Reload().
    [<CLIEvent>]
    member this.Reloaded : IEvent<string[]> = reloaded.Publish




    [<Obsolete("Use tryGetString instead, it saves too")>]
    member this.Get (key) = tryGet key

    [<Obsolete("Use GetFloat instead, it saves too")>]
    member this.GetFloatSaveDefault (key,def) = this.GetFloat(key,def)

    [<Obsolete("Use GetInt instead, it saves too")>]
    member this.GetIntSaveDefault (key,def) = this.GetInt(key,def)

    [<Obsolete("Use GetBool instead, it saves too")>]
    member this.GetBoolSaveDefault (key,def) = this.GetBool(key,def)

    [<Obsolete("Use Get instead, it saves too")>]
    member this.GetSaveDefault (key,def) = this.GetString(key,def)


