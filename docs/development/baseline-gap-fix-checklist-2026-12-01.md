# 基线缺口修复清单（2026-12-01）

> **依据**：[Wails v3 上游差异与对齐记录](wails-v3-beta-comparison.md) §15（2026-11-30 源码面审计，基线 `wails v3.1.0`）。
> **面向**：参与 Wails.Net 实现的同学。每条缺口给出「现状 / 目标行为 / 改动点 / 测试 / 验收 / 风险」，可直接当任务卡使用。
> **通用约束**：
> - `TreatWarningsAsErrors=true`，不允许新增警告；公共 API 必须有中文 XML 注释，并注明对应的上游 Go 文件。
> - .NET 10 已移除 VSTest，**不能用 `dotnet test`**，测试统一用 `dotnet run --project tests/<项目>/<项目>.csproj`（见 [测试指南](testing-guide.md) §4.1）。
> - 测试框架仅 TUnit；不引入新依赖。
> - 每项完成后回填 §15.4 的「现状」列，并在 §15.5 追加实现记录（文件 + 行为 + 未验证项）。

## 0. 总览

| 编号 | 缺口 | 优先级 | 平台 | 依赖 | 建议提交粒度 |
|------|------|--------|------|------|-------------|
| FIX-01 | `SetZoom` 值域校验与 frameless 钳制 | P1 | Windows / Linux / macOS / Android | 无 | 1 提交 |
| FIX-02 | Linux `WebviewGpuPolicy` 选项 | P1 | Linux | Linux 实机验证 | 1 提交 |
| FIX-03 | Windows CDP 子会话 + keepalive + 嵌套 Worker 转发 | P1 | Windows | 需 GUI 手测 | 2 提交（子会话 / keepalive+转发） |
| FIX-04 | 无边框窗口标题栏双击行为 | P2 | Windows / Linux / macOS | macOS 实机验证 | 1 提交 |
| FIX-05 | `PanicHandler` 可替换钩子与 `PanicDetails` | P2 | 核心（全平台） | 无 | 1 提交 |
| FIX-06 | 托盘标签 ANSI 分段着色 | P2 | macOS | 可判定「不实现」 | 0～1 提交 |

建议合并顺序：**FIX-01 → FIX-03 → FIX-05 → FIX-02 → FIX-04 → FIX-06**（前两项是确定的行为缺陷，后三项受实机验证条件约束）。

> **实施状态（2026-12-01）**：6 项全部已按上述顺序落地，逐项实现记录、偏差说明与未验证项见
> [Wails v3 上游差异与对齐记录](wails-v3-beta-comparison.md) **§15.8**。各卡下方「验收」中的 GUI/实机项仍未执行。

| 编号 | 状态 | 主要产出 |
|------|------|----------|
| FIX-01 | ✅ 已实现，10 例单测通过 | `ZoomValidator` + 4 平台 `SetZoom` 接线 |
| FIX-03 | ✅ 已实现，9 例单测通过 | CDP 子会话 + keepalive + 嵌套 Worker 转发（GUI 待测） |
| FIX-05 | ✅ 已实现，6 例单测通过 | `PanicDetails` + `PanicHandler` + 去重 |
| FIX-02 | ✅ 已实现，4 例单测通过 | `WebviewGpuPolicy` + WebKit 映射（实机待验） |
| FIX-04 | ✅ 已实现，11 例单测通过 | 双击脚本 + 解析器 + Windows/macOS 入口（Linux 无消息通道） |
| FIX-06 | ✅ 已实现（方案 A），6 例单测通过 | `AnsiStripper` + 三平台 `SetLabel` |

---

## FIX-01 `SetZoom` 值域校验与 frameless 钳制

**优先级**：P1　**上游依据**：`v3/pkg/application/zoom.go:11-21`（`zoomFactor`），调用点 `webview_window_windows.go:1036`、`webview_window_darwin_shared.go:75`、`linux_cgo.go:1369`、`linux_cgo_gtk3.go:2032`、`linux_purego.go:1039`、`linux_purego_gtk3_generated.go:1380`。

### 现状

| 平台 | 位置 | 行为 |
|------|------|------|
| Windows | `Win32WebviewWindow.cs:3042-3049`（float 重载）、`:3055-3062`（double 重载） | 直接 `_controller.ZoomFactor = zoom`，无校验 |
| Windows（初始） | `Win32WebviewWindow.cs:625-628`、`:750-754` | `_options.Zoom != 1.0` 时直接应用 |
| Linux | `LinuxWebviewWindow.cs:1904-1908` | 直接 `_webView?.SetZoomLevel(zoom)` |
| Linux（初始） | `LinuxWebviewWindow.cs:381` | `SetZoom(_options.Zoom)`，同样无校验 |
| macOS | `MacOSWebviewWindow.cs:1598-1607` | `if (_webView is not null && zoom >= 1.0)` —— **全局**门槛，非 frameless 限定 |
| Android | `AndroidWebviewWindow.cs:466-472` | 需一并接线 |
| ServerMode | `ServerWebviewWindow.cs:195-203` | no-op，保持不变 |

全仓 `IsNaN` / `IsInfinity` 命中数为 0（已确认无任何值域守卫）。

### 目标行为（逐条对齐 `zoomFactor`）

1. `zoom <= 0`、`double.NaN`、`double.PositiveInfinity`、`double.NegativeInfinity` → **丢弃**（不调用平台 API，保持当前缩放不变）。
2. `Frameless == true && zoom < 1.0` → 下发 `1.0`（frameless 窗口的拖拽/缩放热区未按缩放调整，见上游 issue #4590）。
3. 其余值原样下发，包括**非 frameless 的 `zoom < 1`**（当前 macOS 会静默忽略，属行为缺陷）。
4. 初始 `_options.Zoom` 走同一入口（非法配置值同样丢弃并记一条 Debug 日志，便于排查）。

### 改动点

1. **新增** `src/Wails.Net.Application/Windows/ZoomValidator.cs`（`internal static class`，与 `DragRegionHelper` 同目录，便于各平台复用）：
   ```csharp
   internal static bool TryNormalize(double zoom, bool frameless, out double factor)
   ```
   - 注释标注「对应 Wails v3 Go 版本 `zoom.go` 中的 `zoomFactor`」。
   - 用 `double.IsNaN` / `double.IsInfinity`；不要用 `Math.Abs` 比较（避免精度陷阱）。
2. **Windows**：`SetZoom(float)` / `SetZoom(double)` 与两处初始应用统一改为
   `if (!ZoomValidator.TryNormalize(zoom, _options.Frameless, out var factor)) return;`
   - `SetZoomLevel(float)` 语义是「级别」不是比例，上游无对应，**不要**套用比例规则；只加 `double.IsFinite(level)` 守卫即可（并在注释中说明此差异）。
3. **Linux**：`SetZoom(float)` 与 `:381` 初始应用同上；`_options.Frameless` 从窗口选项读取。
4. **macOS**：删除 `zoom >= 1.0` 门槛，改为 `TryNormalize(zoom, _options.Frameless, ...)`；`_webView.Magnification = (nfloat)factor`。
5. **Android**：`SetZoom(float)` 接 `TryNormalize(zoom, frameless: false, ...)`（Android 无 frameless 拖拽区语义）。
6. **ServerMode**：维持 no-op，不做改动。

### 测试

新增 `tests/Wails.Net.Application.Tests/ZoomValidatorTests.cs`（TUnit，`[NotInParallel]` 非必需）：

| 用例 | 输入 | 期望 |
|------|------|------|
| 零与负数 | `0`、`-1` | `false`，`factor` 未定义/0 |
| 非有限值 | `NaN`、`+Inf`、`-Inf` | `false` |
| frameless 钳制 | `(0.5, frameless: true)` | `true`, `1.0` |
| frameless 放大 | `(2.0, frameless: true)` | `true`, `2.0` |
| 有框缩小 | `(0.5, frameless: false)` | `true`, `0.5` |
| 边界 | `(1.0, frameless: true)` | `true`, `1.0` |

平台侧若已有 `IWebviewWindowImpl` 的可观察桩（参考 `tests/Wails.Net.Application.Tests/Stubs/`），补一条「非法值未下发到 impl」的用例；成本高则只测 validator，并在实现记录中说明。

### 验收

- `dotnet build Wails.Net.slnx -c Debug` 零错误零警告。
- `dotnet run --project tests/Wails.Net.Application.Tests/Wails.Net.Application.Tests.csproj` 全绿。
- GUI 手测（`WAILS_RUN_GUI_TESTS=1`）：frameless 窗口 `SetZoom(0.5)` 无效果且不抛异常；macOS 有框窗口 `SetZoom(0.8)` 生效（本轮修复前无效）。

### 风险

- Windows 非法值的行为由「WebView2 抛 `ArgumentException`」变为「静默忽略」——属预期对齐，但需在 CHANGELOG 注明，避免调用方依赖异常。
- macOS 非 frameless 窗口将首次支持缩小，视觉行为变化需在发布说明中列出。

---

## FIX-02 Linux `WebviewGpuPolicy`

**优先级**：P1　**上游依据**：`webview_window_options.go:889-899`（枚举与 `LinuxOptions.WebviewGpuPolicy`）、`linux_cgo.go:1168-1181`（GTK4 应用点）、`linux_cgo_gtk3.go:1595-1607`（GTK3 应用点）。

### 现状

- `src/Wails.Net.Application/Options/LinuxOptions.cs` 只有 5 个字段（`WebviewUserDataPath` / `AdditionalBrowserArgs` / `EnabledFeatures` / `DisabledFeatures` / `WndClass`），**无** `WebviewGpuPolicy`。
- `LinuxWebviewWindow.CreateWebView()`（`:525-550`）已持有 `WebKit.Settings`（`_webView.GetSettings()`），仅设置 JS 与 DevTools，硬件加速策略恒为 WebKitGTK 默认值。

### 目标行为

1. 新增公共枚举 `WebviewGpuPolicy { Always = 0, OnDemand = 1, Never = 2 }`（**顺序与上游 iota 一致**，避免序列化/配置值错位）。
2. `LinuxOptions.WebviewGpuPolicy` 默认 `Always`——与 Go 零值一致，保证不改变现有行为。
3. 应用规则（对齐上游）：
   - `Always` → `WEBKIT_HARDWARE_ACCELERATION_POLICY_ALWAYS`；
   - `Never` → `..._NEVER`；
   - `OnDemand` → 本项目使用 **GirCore.WebKit-6.0（GTK4 / WebKitGTK 6.0）**，该策略已被上游移除，**降级为 `Always`** 并记一条 `LogDebug`（上游 `default` 分支同样回落 `ALWAYS`）。
4. 设置时机必须在首次 `LoadUri` 之前（与上游在创建 webview 时一次性设置一致）。

### 改动点

1. `src/Wails.Net.Application/Options/LinuxOptions.cs`：新增属性 + 中文注释（标注上游 `webview_window_options.go:889-899`）。
2. 枚举可与 `LinuxOptions` 同文件（项目现有 `Platform/ServerMode` 等小类型习惯），或独立 `WebviewGpuPolicy.cs`；注意**类名不得与命名空间同名**。
3. `LinuxWebviewWindow.CreateWebView()`：在 `settings.SetEnableJavascript(...)` 附近按枚举设置硬件加速策略。
   - GirCore 0.8.1 已暴露 `WebKit.Settings` 的 `HardwareAccelerationPolicyPropertyDefinition` / `SetHardwareAccelerationPolicy`（已确认符号存在）；**枚举成员名在实现时确认**（GIR 为 `ALWAYS/ON_DEMAND/NEVER`，GirCore 通常生成 `Always/OnDemand/Never`）。
4. 选项来源：确认 `ApplicationOptions.Linux` 在 `LinuxPlatformApp` 创建窗口时是否传入窗口（`_options` 现为窗口选项）；若传递链缺失，需在 `LinuxPlatformApp` 保存应用级 `LinuxOptions` 并在 `CreateWebView` 读取。**不要**把应用级选项塞进 `WebviewWindowOptions`。

### 测试

- `tests/Wails.Net.Application.Tests/PlatformOptionsTests.cs`：
  - 更新既有 `LinuxOptions_Default_AllFieldsNull`（新字段默认非 null，断言 `WebviewGpuPolicy == WebviewGpuPolicy.Always`）。
  - 新增赋值/往返断言（含非法枚举值处理策略：直接使用枚举，不额外校验）。
- Linux 平台测试项目 `tests/Wails.Net.Application.Linux.Tests`：若存在可在 Windows 主机运行的纯逻辑测试，补一条「枚举 → WebKit 策略」映射函数测试（建议把映射抽成 `internal static` 纯函数，便于单测）。

### 验收

- Windows 主机：`dotnet build` 通过（Linux 项目可交叉编译）。
- Linux 实机：设置 `Never` 后启动，`ps aux | grep -i webkit` 不应出现 GPU 相关进程；页面 `canvas.getContext('webgl')` 返回 `null` 或降级；设置 `Always` 时 WebGL 可用。
- 默认配置（不设置该字段）行为与修复前完全一致。

### 风险

- 默认值若误设为 `OnDemand`/`Never`，会改变既有用户行为 → 必须 `Always`。
- GTK4 下 `OnDemand` 不可用，需在 XML 注释里显式说明「GTK4 降级为 Always」，避免使用者误解。

---

## FIX-03 Windows CDP 子会话 + keepalive + 嵌套 Worker 转发

**优先级**：P1　**上游依据**：`request_cancellation_windows.go`（`enableSession` / `configure` / `targetEvent` / `keepaliveEvent` / `close`）、`request_keepalive_windows.js`（51 行）、`worker_forwarding_windows.js`（151 行），issue wails#6128。

### 现状

`src/Wails.Net.Application.Windows/WindowsRequestCancellation.cs` 只在**根会话**启用 `Network` + `Fetch`（`:133-155`），文件头注释 `:26-29` 明确写着：

> 与 Go 的差异（本次显式未实现，属独立子特性）：Go 版本还实现了 Keepalive 绑定脚本与 `Target.setAutoAttach` 子会话（worker）跟踪。

因此当前缺三件事，且**第 1、2 项此前未进入审计清单**（§15.4 第 3 项只覆盖了 worker 转发）：

1. **keepalive 请求身份**：前端 `fetch(..., {keepalive: true})` 指向 `wails.localhost` 时，WebView2 在导航时会对这些请求报 `ERR_ABORTED`，上游用 `__wailsAssetKeepalive` binding + URL fragment 标记保留这类请求。
2. **worker 子会话跟踪**：`Target.setAutoAttach` + `waitForDebuggerOnStart` 让 worker 在首个脚本前暂停，才能做第 3 项注入，并让子会话 `Network` 终态参与请求取消。
3. **嵌套 Worker 转发脚本**：WebView2 不返回「由 Worker 经资产服务器请求的 Worker 脚本」，嵌套 Worker 永不启动（wails#6128），需替换 `globalThis.Worker` 走 blob URL `import` 原绝对 URL。

### 目标行为

1. 根会话命令序列：`Network.enable` → `Runtime.enable` → `Runtime.addBinding{name:"__wailsAssetKeepalive"}` → `Page.enable` → `Page.addScriptToEvaluateOnNewDocument{source: keepaliveScript}` → `Fetch.enable` → `Target.setAutoAttach{autoAttach:true, waitForDebuggerOnStart:true, flatten:true}`。
2. 收到 `Target.attachedToTarget`：对该 `sessionId` 依次下发 `Network.enable` → `Runtime.enable` → `Runtime.addBinding` → `Runtime.evaluate(keepaliveScript)` → `Runtime.evaluate(workerForwardingScript)`（**optional**，失败只记日志）→ `Runtime.runIfWaitingForDebugger`；恢复失败时用根会话 `Target.detachFromTarget` 兜底释放暂停的 worker。
3. `Fetch.requestPaused` 时：URL fragment 含 `&__wails_keepalive=<uuid>` → 取该 keepalive 身份对应令牌；否则按 `networkId` 新建登记（对齐上游 `requestToken`）。
4. `Runtime.bindingCalled`：解析 `{ID, State}`（`start` / `failed` / `abort` / `end`），驱动 keepalive 令牌的建立与取消；`Runtime.executionContextDestroyed` / `executionContextsCleared` 时 retire 该上下文的 keepalive。
5. `Close()`：先 `Target.setAutoAttach{false}`（释放暂停中的 worker），再 `Runtime.removeBinding`、`Page.removeScriptToEvaluateOnNewDocument`，最后 `Fetch.disable`、退订。

### 改动点

1. **内嵌脚本**：把上游 `request_keepalive_windows.js`、`worker_forwarding_windows.js` 原样落到 `src/Wails.Net.Application.Windows/Scripts/`，以 `EmbeddedResource` 或 `const string` 引入（项目已有内嵌 JS 先例，选成本最低者）；**保留脚本内的英文原注释**（含 wails#6128 背景），另在 C# 侧加中文注释说明用途与来源。
2. **会话能力**：当前 `CallAsync` 只调用根会话（`_webview.CallDevToolsProtocolMethodAsync`）。子会话需要 WebView2 的 session 重载（`CallDevToolsProtocolMethodForSessionAsync` 或等价 API）——实现时以 SDK 1.0.4314.35 实际签名为准，封装 `CallAsync(string sessionId, string method, string parameters)`，根会话传 `""`。
3. **状态结构**：新增 `Dictionary<string, HashSet<string>> _keepaliveOwners`（`id → {session, executionContextId}`）；`_owners`（`networkId → sessionId`）用于 detached 时批量取消。
4. **命令顺序**：`Fetch.enable` 必须在 `Target.setAutoAttach` 之前（否则首批 worker 的 Fetch 拦截未生效）；根会话 `Page.enable` 失败要视为阻断（与上游 `done(err)` 一致），worker 内的 optional 命令失败仅告警。
5. 删除 `:26-29` 的「未实现」注释，改为实现说明（含 keepalive 与子会话两段）。

### 测试

- 单元（可在 Windows 主机跑）：
  - keepalive URL fragment 解析（含/不含 `&__wails_keepalive=`、非法 UUID 长度）。
  - `bindingCalled` 载荷解析的状态机（`start→end`、`start→abort`、`start→failed`、未知状态）。
  - `Target.attachedToTarget` / `detachedFromTarget` 的 owner 清理。
  - 建议把「命令序列构造」抽成纯函数（返回 `(session, method, params, optional)` 列表）以便断言顺序，这是本项最值得测的部分。
- GUI 手测（`WAILS_RUN_GUI_TESTS=1`）：
  1. 页面 `new Worker('/nested-inner.js')`（由资产服务器提供）在**另一个 Worker 内部**创建 → 应正常启动并回传消息（修复前静默失败）。
  2. 导航离开时 `fetch(url, {keepalive:true})` 的资产请求仍能完成（后端处理器拿到完整请求）。
  3. 既有 `WebSocket`/`Fetch` 取消用例不回归。

### 验收

- 构建零警告；既有 `tests/Wails.Net.Application.Windows.Tests` 全量通过（GUI 用例跳过数不变）。
- 手测三项均通过，且页面无 JS 卡死（auto-attach 恢复失败会导致页面挂起，必须验证兜底 detach 生效）。

### 风险

- **最高风险项**：`waitForDebuggerOnStart` 让 worker 暂停，若 `runIfWaitingForDebugger` 因运行时限制失败，页面 JS 会卡死 → 必须有 `Target.detachFromTarget` 兜底，且任何注入异常不得中断会话初始化。
- 内嵌脚本替换 `globalThis.Worker`，会影响所有用 Worker 的页面（Emscripten、wasm 线程池）→ 只对 `http://wails.localhost` 同源 URL 生效，其他 URL 直接透传（脚本已按此实现，勿自行简化）。
- 与 FIX-01 无耦合，可独立合入。

---

## FIX-04 无边框窗口标题栏双击行为

**优先级**：P2　**上游依据**：`webview_window.go:862-865`（`wails:drag:doubleclick` 分派）、`webview_window_titlebar_doubleclick.go:3-13`、`titlebar_doubleclick_action.go:11-21`、`webview_window_darwin.go:51`（`AppleActionOnDoubleClick`）。

### 现状

- 前端拖拽脚本只发 `wails:drag`（`src/Wails.Net.Application/Windows/DragRegionHelper.cs:66-87` 的 `mousedown` 分支、`:127-143` 的 `postMessage` 封装）。
- 后端只识别 `wails:drag`（`Win32WebviewWindow.cs:1608` `DragMessageType`、`:1560-1620` 分发），全仓无 `wails:drag:doubleclick`。
- 结论：**frameless 窗口把自定义标题栏设为拖拽区后，双击不会最大化/最小化**（有框标准窗口由 AppKit 默认行为处理，不受影响）。

### 目标行为

1. 拖拽区内双击（`MouseEvent.detail === 2`）不发 `wails:drag`，改发 `wails:drag:doubleclick`。
2. 后端收到后按平台偏好分派：macOS 读取 `NSUserDefaults` 的 `AppleActionOnDoubleClick`（空/`Maximize` → 最大化切换；`Minimize` → 最小化；其他 → 无操作）；Windows / Linux 恒为最大化切换。
3. 窗口处于全屏时直接返回（不切换最大化）。

### 改动点

1. `DragRegionHelper.GetDragRegionScript()`：`mousedown` 分支内先判 `if (e.detail === 2) { post('wails:drag:doubleclick'); return; }`，并**不再调用** `__wails_startDrag__`（避免双击第二次按下触发一次拖拽抖动）。
2. `DragRegionHelper` 新增 `GetTitlebarDoubleClickScript(uint windowId)` 或在现有回调脚本里注册 `window.__wails_titlebarDoubleClick__`（与 `__wails_startDrag__` 同款 postMessage 通道）。
3. 核心层新增 `TitlebarDoubleClickAction`（`ToggleMaximise` / `Minimise` / `None`）解析器：
   - macOS 侧读偏好（`MacOSWebviewWindow` 已有 `#if MACOS` 分支，可在其中 `Foundation.NSUserDefaults.StandardUserDefaults.StringForKey("AppleActionOnDoubleClick")`）；
   - 非 macOS 直接返回 `ToggleMaximise`。
4. 三平台消息入口加分支：`Win32WebviewWindow`（`:1560-1620`）、`LinuxWebviewWindow`（同一消息入口 + `:1146-1148` 注入点）、`MacOSWebviewWindow`（webkit message handler）→ 调 `HandleTitlebarDoubleClick()`，实现为 `IsFullscreen() ? return : switch(action)`。

### 测试

- 解析函数纯逻辑单测（`""` / `"Maximize"` / `"Minimize"` / `"None"` / 未知值）。
- GUI 手测（macOS 必须有实机）：frameless + `--wails-draggable: drag` 区域双击；系统设置切换为「最小化」后行为跟随；全屏下双击无反应。

### 验收

- 有框窗口行为不变（回归重点）；frameless 窗口双击符合系统偏好。
- 单击拖拽仍正常（双击不得触发两次 drag）。

### 风险

- 双击的第二下 `mousedown` 若先触发 `startDrag`，会出现「窗口跟手一下再最大化」的抖动 → 必须在 `detail === 2` 分支 **return 前** 阻止默认行为与冒泡。
- macOS 偏好读取失败时按 `Maximize` 兜底（与上游一致）。

---

## FIX-05 `PanicHandler` 可替换钩子与 `PanicDetails`

**优先级**：P2　**上游依据**：`panic_handler.go:50-104`（`PanicDetails` / `processPanic` / `defaultPanicHandler`）。

### 现状

`src/Wails.Net.Application/Hosting/DesktopHostedService.cs:118-136` 注册了 `AppDomain.UnhandledException` 与 `TaskScheduler.UnobservedTaskException`，但**只写日志**，没有可替换回调，也没有结构化的异常载荷。

### 目标行为

1. `ApplicationOptions.PanicHandler`（`Action<PanicDetails>?`）可注入；设置后由它接管上报，未设置时保持现有日志行为（等价上游 `defaultPanicHandler`）。
2. 新增 `PanicDetails`：`Exception Error`、`string StackTrace`、`string FullStackTrace`、`DateTimeOffset Time`。
3. 明确的语义差异（写进 XML 注释）：.NET 没有 Go `recover` 的对等能力，因此**只做上报，不能阻止进程终止**；`AppDomain.UnhandledException` 触发时进程通常已在终止路径上。

### 改动点

1. 新增 `src/Wails.Net.Application/Errors/PanicDetails.cs`（命名空间 `Wails.Net.Application.Errors`，**类名不得与命名空间同名**）。
2. `ApplicationOptions` 新增 `PanicHandler` 属性（中文注释标注上游 `panic_handler.go`）。
3. `DesktopHostedService.RegisterGlobalExceptionHandlers()`：抽出 `ReportPanic(Exception, bool isTerminating)`——
   - 构造 `PanicDetails`（`FullStackTrace` 用 `Environment.StackTrace`，`StackTrace` 用 `ex.ToString()` 或 `ex.StackTrace ?? ""`）；
   - 若 `PanicHandler` 非空 → `try { PanicHandler(details); } catch (Exception hookEx) { _logger.LogError(hookEx, "PanicHandler 抛异常"); }`；
   - 否则走现有 `LogError`。
4. 去重：`TaskScheduler.UnobservedTaskException` 与 `AppDomain.UnhandledException` 可能对同一异常各触发一次 → 用 `ConditionalWeakTable<Exception, object>` 或 `HashSet<int>`（`RuntimeHelpers.GetHashCode`）标记已上报，避免第三方上报端重复计数。

### 测试

- `tests/Wails.Net.Application.Tests/`：构造 `ApplicationOptions` + 假 `ILogger`，手工 `Raise` 事件（或直接测抽出的 `ReportPanic`，把它设为 `internal` 并对测试工程开放 `InternalsVisibleTo`，与仓库既有做法一致）：
  - 设置 `PanicHandler` → 回调收到 1 次、字段非空；
  - 未设置 → 日志 1 条 Error；
  - 回调自身抛异常 → 不外溢，另记 1 条 Error。

### 验收

- 现有宿主启动/停止用例全绿；`PanicHandler` 未设置时日志格式与修复前一致（避免破坏既有日志检索）。

### 风险

- `UnhandledException` 处于终止路径，回调内**禁止**同步阻塞或抛异常（需在文档与注释中强调）。
- 若用户回调内调用 Wails API，可能与正在关闭的应用竞争 → 注释说明「仅用于上报，勿做 UI 操作」。

---

## FIX-06 托盘标签 ANSI 分段着色（可判定「不实现」）

**优先级**：P2　**上游依据**：`systemtray.go:12-26`（`SystemTrayLabelPart` / `SystemTrayLabelParser` / `stripANSI`）。

### 现状

`src/Wails.Net.Application.MacOS/MacOSSystemTray.cs:109-117` 直接把字符串赋给 `_statusItem.Button.Title`。带 ANSI 颜色的标签会原样显示 `\u001b[31m...`。

### 目标行为与取舍

上游以 **Go 包级变量** `SystemTrayLabelParser` 暴露扩展点（可直接替换函数），这在 .NET 中没有对等惯用法（全局可变静态状态不可取）。因此提供两个方案：

- **方案 A（建议先做，成本低）**：只做 ANSI 剥离，不渲染颜色。新增 `internal static string AnsiStripper.Strip(string)`，`SetLabel` 前调用；纯逻辑可单测。
- **方案 B（完整，成本高）**：`TrayPlugin.LabelParser` 委托 + macOS `NSAttributedString` 分段着色。需要 macOS 实机 + 富文本标题渲染，工作量与收益不匹配。
- **方案 C（判定不实现）**：若团队判定该能力不移植，需在 [Wails.Net vs Wails v3 能力矩阵](../comparison-with-wails-v3.md) 的托盘小节写明「Go 包级变量无 .NET 对等物，成本高于收益，不实现」，并在 §15.4 第 6 项标记 ⛔ 不适用。

### 改动点（方案 A）

1. 新增 `src/Wails.Net.Application/…/AnsiStripper.cs`（放 `Platform` 或 `Utilities`，与托盘实现同层）。
2. 覆盖 `\u001b[...m` 之外的常见序列（光标移动/清屏）也一并剥离，避免残留控制字符。
3. `MacOSSystemTray.SetLabel` 与 `Win32SystemTray`/`LinuxSystemTray` 的 `SetLabel` 统一走 `AnsiStripper.Strip`（保持三平台一致，虽然上游只在 macOS 渲染颜色）。

### 测试

- `AnsiStripperTests`：纯文本原样返回；`\u001b[31mred\u001b[0m` → `red`；多段嵌套；不完整序列不抛异常。

### 验收

- 托盘标签不含控制字符；既有 `SystemTrayDefaultsTests` 不回归。
- 若选方案 C，只需文档改动 + §15.4 状态回填。

---

## 附：本轮不做的事

- 不升级基线（仍为 `v3.1.0`），不改 `Directory.Packages.props` 中的任何版本。
- 不为上述缺口引入新依赖（尤其不引入 ANSI 解析库，方案 A 手写足够）。
- 不在本清单内处理 §15.4 未列出的项（如 `SystemTrayLabelPart` 富文本、`MenuitemSelectors` 等），避免范围膨胀。

## 附：完成后回填位置

1. `docs/development/wails-v3-beta-comparison.md` §15.4「现状」列改为 ✅ 已实现 / ⛔ 不适用，并注明提交号。
2. 同文件 §15.5 追加实现记录（改动文件、行为对齐点、未验证项）。
3. 若涉及用户可见行为变化，在 §15.7 基线维护结论中追加一行。
