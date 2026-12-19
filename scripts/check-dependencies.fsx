open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Xml.Linq

let client = new HttpClient()
let report name current (latest:string) =
    let a,b = Version.Parse(string current), Version.Parse(latest)
    if b > a then
        let kind = if b.Major <> a.Major then "major" elif b.Minor <> a.Minor then "minor" else "patch"
        printfn "%s %O -> %O (%s)" name current latest kind
let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let jobs = ResizeArray<Async<unit>>()
let schedule name version (url:string) select =
    jobs.Add(async {
        let! json = client.GetStringAsync(url) |> Async.AwaitTask
        use doc = JsonDocument.Parse(json)
        report name version (select doc.RootElement)
    })
let props = XDocument.Load(Path.Combine(root,"Directory.Packages.props"))
for p in props.Descendants(XName.Get "PackageVersion") do
    let name = p.Attribute(XName.Get "Include").Value
    if not (name.StartsWith("Wails.Net.")) then
        schedule name (p.Attribute(XName.Get "Version").Value)
            ("https://api.nuget.org/v3-flatcontainer/"+name.ToLowerInvariant()+"/index.json")
            (fun r -> r.GetProperty("versions").EnumerateArray() |> Seq.map _.GetString()
                      |> Seq.filter (fun v -> not (v.Contains("-"))) |> Seq.last)
let seen = Collections.Generic.HashSet<string * string>()
for folder in ["packages"; "examples"] do
    for dir in Directory.GetDirectories(Path.Combine(root,folder)) do
        let path = Path.Combine(dir, if folder = "examples" then "frontend/package.json" else "package.json")
        if File.Exists(path) then
            use doc = JsonDocument.Parse(File.ReadAllText(path))
            for section in ["dependencies";"devDependencies"] do
                match doc.RootElement.TryGetProperty(section) with
                | true, deps ->
                    for dep in deps.EnumerateObject() do
                        let v = dep.Value.GetString().TrimStart('^','~')
                        if fst (Version.TryParse(v)) && seen.Add((dep.Name,v)) && not (dep.Name.StartsWith("@wailsnet/")) then
                            schedule dep.Name v ("https://registry.npmjs.org/"+dep.Name+"/latest")
                                (fun r -> r.GetProperty("version").GetString())
                | _ -> ()
Async.Parallel(jobs, maxDegreeOfParallelism=6) |> Async.RunSynchronously |> ignore
