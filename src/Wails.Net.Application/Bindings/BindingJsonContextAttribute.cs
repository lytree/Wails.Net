namespace Wails.Net.Application.Bindings;

/// <summary>
/// Selects a System.Text.Json source-generated context for a binding or command
/// parameter. The context must declare JsonSerializable for the parameter type.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class BindingJsonContextAttribute(Type contextType) : Attribute
{
    /// <summary>The source-generated context type used by the binding generator.</summary>
    public Type ContextType { get; } = contextType;
}
