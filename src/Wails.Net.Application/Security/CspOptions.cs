namespace Wails.Net.Application.Security;

/// <summary>
/// 内容安全策略（CSP）配置选项。
/// 对应 Tauri v2 的 CSP 安全配置。
/// </summary>
public sealed class CspOptions
{
    /// <summary>是否启用 CSP（默认 true）</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 原始完整 CSP 头部；非空白时优先于下方结构化指令。
    /// 用于兼容 <c>Wails:App:Security:Csp</c> 字符串配置及需要自定义指令的场景。
    /// </summary>
    public string? RawHeader { get; set; }

    /// <summary>默认来源（default-src），默认 'self'</summary>
    public string DefaultSrc { get; set; } = "'self'";

    /// <summary>脚本来源（script-src），默认 'self'</summary>
    public string ScriptSrc { get; set; } = "'self'";

    /// <summary>样式来源（style-src），默认 'self' 'unsafe-inline'</summary>
    public string StyleSrc { get; set; } = "'self' 'unsafe-inline'";

    /// <summary>图片来源（img-src），默认 'self' data:</summary>
    public string ImgSrc { get; set; } = "'self' data:";

    /// <summary>字体来源（font-src），默认 'self'</summary>
    public string FontSrc { get; set; } = "'self'";

    /// <summary>连接来源（connect-src），默认 'self'</summary>
    public string ConnectSrc { get; set; } = "'self'";

    /// <summary>框架来源（frame-src），默认 'none'</summary>
    public string FrameSrc { get; set; } = "'none'";

    /// <summary>对象来源（object-src），默认 'none'</summary>
    public string ObjectSrc { get; set; } = "'none'";

    /// <summary>构建完整的 CSP 头部值</summary>
    public string BuildHeader()
    {
        if (!Enabled) return string.Empty;
        if (!string.IsNullOrWhiteSpace(RawHeader)) return RawHeader.Trim();

        var directives = new List<string>(8);
        AddDirective(directives, "default-src", DefaultSrc);
        AddDirective(directives, "script-src", ScriptSrc);
        AddDirective(directives, "style-src", StyleSrc);
        AddDirective(directives, "img-src", ImgSrc);
        AddDirective(directives, "font-src", FontSrc);
        AddDirective(directives, "connect-src", ConnectSrc);
        AddDirective(directives, "frame-src", FrameSrc);
        AddDirective(directives, "object-src", ObjectSrc);
        return string.Join("; ", directives);
    }

    /// <summary>
    /// 添加非空 CSP 指令，避免配置原始头部时产生重复或空指令。
    /// </summary>
    private static void AddDirective(ICollection<string> directives, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            directives.Add($"{name} {value.Trim()}");
        }
    }
}
