open System
open System.IO
open System.Text.RegularExpressions

// CI 汇总源码明确声明的能力，原生环境探测结果仍以各平台运行时为准。
let source = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "src"))
let declared (code: string) pattern =
    if Regex.IsMatch(code, pattern, RegexOptions.Multiline) then "已声明" else "未发现"

let rows =
    [ yield "### 平台能力声明（源码静态检查）"
      yield "| 平台 | 原生拖放 | 原生消息通道 | 运行时状态 | 窗口就绪通知 |"
      yield "|---|---|---|---|---|"
      for platform in ["Windows"; "Linux"; "MacOS"; "Android"] do
          let dir = Path.Combine(source, "Wails.Net.Application." + platform)
          let code =
              Directory.GetFiles(dir, "*.cs")
              |> Array.map File.ReadAllText
              |> String.concat "\n"
          let drag = declared code @"^\s*HasNativeDrag\s*=\s*true\b"
          let channel = declared code @"^\s*public\s+bool\s+SupportsNativeMessageChannel\s*=>\s*true\b"
          let status = declared code @"^\s*public\s+WindowRuntimeStatus\?\s+RuntimeStatus\b"
          let ready = declared code @"^\s*static\s+\w+\s*=>.*DispatchWindowEvent.*WindowRuntimeReady"
          yield $"| {platform} | {drag} | {channel} | {status} | {ready} |" ]

let report = String.concat Environment.NewLine rows + Environment.NewLine
printf "%s" report
let summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")
if not (String.IsNullOrWhiteSpace summary) then File.AppendAllText(summary, report)
