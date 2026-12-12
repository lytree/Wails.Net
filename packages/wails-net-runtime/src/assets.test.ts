import { describe, expect, it } from "vitest";
import { convertFileSrc, wails } from "./index.js";

describe("convertFileSrc", () => {
  it("生成同源文件别名地址", () => {
    expect(convertFileSrc("images/logo.png")).toBe("/__wails_assets/images/logo.png");
    expect(wails.convertFileSrc("cover-1.jpg")).toBe("/__wails_assets/cover-1.jpg");
  });

  it.each(["", "..", "/a", "a//b", "a/../b", "a?query", "C:\\files\\a.png"])(
    "拒绝无效资源别名 %s",
    alias => expect(() => convertFileSrc(alias)).toThrow(TypeError),
  );
});
