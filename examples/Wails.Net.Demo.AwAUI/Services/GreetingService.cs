using Wails.Net.Application.Bindings;

namespace HybridDemo;

/// <summary>供自绘组件和源生成绑定共同使用的问候服务。</summary>
public sealed class GreetingService
{
    /// <summary>返回包含调用方名称的问候语。</summary>
    [Binding]
    public string Greet(string name) => $"你好，{name}！";
}
