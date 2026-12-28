// 只读编译后的常量，打包过程不加载插件及其平台依赖，也不运行模块初始化器。
open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Text.Json

let assemblyPath, outputPath = fsi.CommandLineArgs[1], fsi.CommandLineArgs[2]
let export () =
    use stream = File.OpenRead assemblyPath
    use pe = new PEReader(stream)
    let metadata = pe.GetMetadataReader()
    let manifests =
        [| for handle in metadata.TypeDefinitions do
               let nested = metadata.GetTypeDefinition handle
               let parent = nested.GetDeclaringType()
               if not parent.IsNil then
                   let owner = metadata.GetTypeDefinition parent
                   if metadata.GetString owner.Namespace = "Wails.Net.Generated" &&
                      metadata.GetString owner.Name = "WailsGeneratedPermissionManifest" then
                       for fieldHandle in nested.GetFields() do
                           let field = metadata.GetFieldDefinition fieldHandle
                           if metadata.GetString field.Name = "ManifestJson" then
                               let constant = metadata.GetConstant(field.GetDefaultValue())
                               let json = Encoding.Unicode.GetString(metadata.GetBlobBytes constant.Value)
                               use document = JsonDocument.Parse json
                               yield document.RootElement.Clone() |]
    if manifests.Length = 0 then failwithf "缺少插件清单 %s" assemblyPath
    let content = JsonSerializer.Serialize({| version = "1"; plugins = manifests |}, JsonSerializerOptions(WriteIndented = true))
    File.WriteAllText(outputPath, content, UTF8Encoding(false))

export ()
