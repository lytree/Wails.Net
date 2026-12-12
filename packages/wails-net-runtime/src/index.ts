/**
 * @wailsnet/runtime — Wails.Net 前端运行时 SDK（TypeScript）。
 *
 * 自包含 IPC 传输 + 核心 API（wails/call/events/defineCommand）+ 共享类型。
 * 桌面插件封装（window/windows/screen/…/log/store/net/fs 等）与移动端插件
 * （barcodeScanner/biometric/…）已随 M3 迁移至各自 `@wailsnet/plugin-*` 包
 * （按需安装），本包仅保留核心运行时与 re-export 类型。
 *
 * 用法：
 * ```ts
 * import { wails } from "@wailsnet/runtime";
 * import { window } from "@wailsnet/plugin-window";
 *
 * const res = await wails.call("GreetingService.Greet", ["World"]);
 * await window.setTitle("hi");
 * const off = wails.events.on("wails:window:created", (e) => console.log(e));
 * ```
 *
 * 与 `Wails.Net.Generator` 的兼容：源生成器产出的 `wails.bindings.call(id, [args])`
 * 由本包的 `wails.bindings.call` 与 `wails.bindings.id(fullName)` 提供支持。
 */

import {
  bindings,
  call,
  cancel,
  events,
  invoke,
  query,
  wails as coreWails,
  type WailsBindings,
  type WailsEvents,
  type WailsRuntime,
} from "./core/runtime.js";
import {
  installContextMenu,
  openContextMenu,
  type ContextMenuPayload,
  type ContextMenuOptions,
} from "./core/contextmenu.js";

// 底层 / 错误
import { CallError, toCallError } from "./internal/call-error.js";
import { JSONStream, Stream, WailsSocket, type JSONSocket } from "./internal/stream.js";
import { bindingId, transport, unpack, type CancellablePromise } from "./internal/transport.js";
import { fnv1a } from "./internal/fnv1a.js";
import type {
  CallErrorKind,
  WailsCallError,
  WailsEventPayload,
  WailsMessage,
  WailsResponse,
  WailsRuntimeFlags,
} from "./internal/types.js";

/** 命名空间集合（核心 API）。 */
const namespaces = {
  convertFileSrc,
  /**
   * 打开一个在 Go 端用 `app.HandleStream(name, handler)` 声明的双向字节流。
   * server 构建下返回真实 WebSocket，其余情况返回 {@link WailsSocket}。
   */
  Stream,
  /** {@link Stream} 的 JSON 编解码封装（对应 Go 侧 `SendJSON` / `ReceiveJSON`）。 */
  JSONStream,
};

/** Wails.Net 前端 SDK 完整类型。 */
export type WailsSdk = WailsRuntime & typeof namespaces;

/** Wails.Net 前端 SDK 实例。 */
export const wails: WailsSdk = {
  ...coreWails,
  ...namespaces,
};

// ---- 具名导出（兼容 `import { wails } from "@wailsnet/runtime"` 与高级用法）----

export { call, bindings, events, query, invoke, cancel };
export { defineCommand } from "./core/commands.js";

/** 将宿主 Assets.PublishedFiles 中的资源别名转换为当前应用下的 URL。 */
export function convertFileSrc(alias: string): string {
  if (alias.split("/").some(part => !/^[A-Za-z0-9._-]+$/.test(part) || part === "." || part === "..")) {
    throw new TypeError("无效的资源别名");
  }
  return `/__wails_assets/${alias}`;
}

export type { PackMode } from "./core/commands.js";
// 双向通道（RH-IPC-05）
export { createChannel, ChannelClosedError } from "./core/channel.js";
export type { WailsChannel, CreateChannelOptions } from "./core/channel.js";
export { CallError, toCallError };
export { transport, unpack, bindingId, fnv1a };
export { installContextMenu, openContextMenu };
// Streams（Wails v3 beta Streams 机制的前端客户端）
export { Stream, JSONStream, WailsSocket };
export type { JSONSocket };
export type {
  ContextMenuPayload,
  ContextMenuOptions,
  CancellablePromise,
  WailsBindings,
  WailsEvents,
  WailsRuntime,
  CallErrorKind,
  WailsCallError,
  WailsEventPayload,
  WailsMessage,
  WailsResponse,
  WailsRuntimeFlags,
};
export type { EventCallback } from "./core/runtime.js";
export * from "./api/common.js";

export default wails;
