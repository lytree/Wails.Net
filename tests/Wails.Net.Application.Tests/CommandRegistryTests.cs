using TUnit.Core;
using Wails.Net.Application.Commands;

namespace Wails.Net.Application.Tests;

public sealed class CommandRegistryTests
{
    [Test]
    public async Task GetCommandsWithoutSecurityDeclaration_MixedCommands_ListsOnlyImplicitAccess()
    {
        var registry = new CommandRegistry();
        CompiledCommandInvoker invoke = (_, _, _) => Task.FromResult<object?>(null);
        registry.Register("z", invoke).Register("protected", invoke, "files:read").Register("a", invoke);
        await Assert.That(string.Join(",", registry.GetCommandsWithoutSecurityDeclaration())).IsEqualTo("a,z");
    }
}
