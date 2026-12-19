open System
open System.Net.Http
open System.Text.Json

let client = new HttpClient()
client.DefaultRequestHeaders.UserAgent.ParseAdd("Wails.Net-baseline")
let read url =
    let json = client.GetStringAsync(string url).GetAwaiter().GetResult()
    use doc = JsonDocument.Parse(json)
    doc.RootElement.Clone()
let field (key:string) (element:JsonElement) = element.GetProperty(key).GetString()
let releases =
    try
        (read "https://api.github.com/repos/wailsapp/wails/releases?per_page=100").EnumerateArray()
        |> Seq.filter (fun r -> not (r.GetProperty("draft").GetBoolean()))
        |> Seq.map (fun r -> field "tag_name" r, r.GetProperty("prerelease").GetBoolean())
        |> Seq.toArray
    with :? HttpRequestException as ex ->
        eprintfn "Releases 查询失败 (%s)，仅核对 Git 标签，无法确认发布状态。" ex.Message
        Environment.ExitCode <- 2
        let info = Diagnostics.ProcessStartInfo("git", "ls-remote --refs --sort=-version:refname --tags https://github.com/wailsapp/wails.git v3.*")
        info.RedirectStandardOutput <- true
        info.UseShellExecute <- false
        use git = Diagnostics.Process.Start(info)
        let output = git.StandardOutput.ReadToEnd()
        git.WaitForExit()
        if git.ExitCode <> 0 then failwith "Git 标签查询失败"
        output.Split([|'\n';'\r'|], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun line -> let tag = line.Split('/') |> Array.last in tag, tag.Contains("-"))
let tags = read "https://registry.npmjs.org/@wailsio%2fruntime"
let check channel expected prerelease =
    let tag =
        releases
        |> Seq.find (fun (name,preview) ->
            name.StartsWith("v3.") && preview = prerelease &&
            (if prerelease then name.Contains("-nightly.") else not (name.Contains("-"))))
        |> fst
    let npm = "v" + field channel (tags.GetProperty("dist-tags"))
    printfn "%s GitHub=%s npm=%s baseline=%s" channel tag npm expected
    if tag <> expected || tag <> npm then
        printfn "https://github.com/wailsapp/wails/compare/%s...%s" expected tag
        Environment.ExitCode <- 1
check "latest" "v3.1.0" false
check "nightly" "v3.2.0-nightly.20261216" true
