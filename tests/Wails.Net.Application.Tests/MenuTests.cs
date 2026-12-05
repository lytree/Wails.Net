using Wails.Net.Application.Menus;

namespace Wails.Net.Application.Tests;

/// <summary>
/// Menu 和 MenuItem 的单元测试（TUnit）。
/// </summary>
public sealed class MenuTests
{
    [Test]
    public async Task Constructor_Default_CreatesEmptyMenu()
    {
        // 安排与操作
        var menu = new Menu();

        // 断言
        await Assert.That(menu.Items).IsNotNull();
        await Assert.That(menu.Items.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Constructor_WithLabel_SetsLabel()
    {
        // 安排与操作
        var menu = new Menu("File");

        // 断言
        await Assert.That(menu.Label).IsEqualTo("File");
    }

    [Test]
    public async Task AddMenuItem_AddsItemToCollection()
    {
        // 安排
        var menu = new Menu();

        // 操作
        var item = menu.AddMenuItem("Open");

        // 断言
        await Assert.That(menu.Items.Count).IsEqualTo(1);
        await Assert.That(item.Label).IsEqualTo("Open");
        await Assert.That(menu.Items[0]).IsSameReferenceAs(item);
    }

    [Test]
    public async Task AddCheckboxMenuItem_SetsCheckboxProperties()
    {
        // 安排
        var menu = new Menu();

        // 操作
        var item = menu.AddCheckboxMenuItem("Auto-save", true);

        // 断言
        await Assert.That(item.IsCheckbox).IsTrue();
        await Assert.That(item.Checked).IsTrue();
        await Assert.That(item.Label).IsEqualTo("Auto-save");
    }

    [Test]
    public async Task AddSubmenu_ReturnsMenuWithIsSubMenuTrue()
    {
        // 安排
        var menu = new Menu();

        // 操作
        var submenu = menu.AddSubmenu("Recent");

        // 断言
        await Assert.That(submenu.IsSubMenu).IsTrue();
        await Assert.That(submenu.Label).IsEqualTo("Recent");
    }

    [Test]
    public async Task AddSeparator_AddsSeparatorItem()
    {
        // 安排
        var menu = new Menu();

        // 操作
        menu.AddSeparator();

        // 断言
        await Assert.That(menu.Items.Count).IsEqualTo(1);
        await Assert.That(menu.Items[0].IsSeparator).IsTrue();
    }

    [Test]
    public async Task Clear_RemovesAllItems()
    {
        // 安排
        var menu = new Menu();
        menu.AddMenuItem("Open");
        menu.AddMenuItem("Close");
        await Assert.That(menu.Items.Count).IsEqualTo(2);

        // 操作
        menu.Clear();

        // 断言
        await Assert.That(menu.Items.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GenerateID_ReturnsUniqueIDs()
    {
        // 操作
        var id1 = MenuItem.GenerateID();
        var id2 = MenuItem.GenerateID();

        // 断言
        await Assert.That(id1).IsNotEqualTo(id2);
    }

    [Test]
    public async Task Update_NoImpl_DoesNotThrow()
    {
        // 安排
        var menu = new Menu();

        // 操作（无平台实现时应为无害 no-op）
        menu.Update();

        // 断言
        await Assert.That(menu.Impl).IsNull();
    }

    [Test]
    public async Task Update_WithImpl_DelegatesToUpdateMenuItem()
    {
        // 安排
        var menu = new Menu();
        var impl = new RecordingMenuImpl();
        menu.Impl = impl;
        var item = menu.AddMenuItem("Open");

        // 操作
        menu.Update();

        // 断言
        await Assert.That(impl.Updated.Count).IsEqualTo(1);
        await Assert.That(impl.Updated[0]).IsSameReferenceAs(item);
    }

    [Test]
    public async Task Append_WithImpl_DelegatesToAddMenuItem()
    {
        // 安排
        var menu = new Menu();
        var impl = new RecordingMenuImpl();
        menu.Impl = impl;

        // 操作
        var item = menu.AddMenuItem("Open");

        // 断言
        await Assert.That(impl.Added).IsNotNull();
        await Assert.That(impl.Added!.Count).IsEqualTo(1);
        await Assert.That(impl.Added![0]).IsSameReferenceAs(item);
    }

    [Test]
    public async Task Clear_WithImpl_DelegatesToRemoveMenuItem()
    {
        // 安排
        var menu = new Menu();
        var impl = new RecordingMenuImpl();
        menu.Impl = impl;
        menu.AddMenuItem("Open");
        menu.AddMenuItem("Close");

        // 操作
        menu.Clear();

        // 断言
        await Assert.That(impl.Removed.Count).IsEqualTo(2);
        await Assert.That(menu.Items.Count).IsEqualTo(0);
    }

    /// <summary>
    /// 记录调用的菜单平台实现，用于验证 <see cref="Menu"/> 到 <see cref="IMenuImpl"/> 的委托。
    /// </summary>
    private sealed class RecordingMenuImpl : IMenuImpl
    {
        /// <summary>通过 UpdateMenuItem 更新的菜单项。</summary>
        public List<MenuItem> Updated { get; } = new();

        /// <summary>通过 AddMenuItem 添加的菜单项。</summary>
        public List<MenuItem> Added { get; } = new();

        /// <summary>通过 RemoveMenuItem 移除的菜单项。</summary>
        public List<MenuItem> Removed { get; } = new();

        /// <inheritdoc />
        public void Show() { }

        /// <inheritdoc />
        public void Hide() { }

        /// <inheritdoc />
        public void AddMenuItem(MenuItem item, int position) => Added.Add(item);

        /// <inheritdoc />
        public void RemoveMenuItem(MenuItem item) => Removed.Add(item);

        /// <inheritdoc />
        public void UpdateMenuItem(MenuItem item) => Updated.Add(item);

        /// <inheritdoc />
        public void AddSubmenu(Menu submenu, int position) { }

        /// <inheritdoc />
        public void Destroy() { }

        /// <inheritdoc />
        public void SetLabel(string label) { }

        /// <inheritdoc />
        public void SetEnabled(bool enabled) { }

        /// <inheritdoc />
        public void SetChecked(bool @checked) { }

        /// <inheritdoc />
        public void SetAccelerator(string accelerator) { }

        /// <inheritdoc />
        public void SetBitmap(byte[]? bitmap) { }

        /// <inheritdoc />
        public void ApplyRole(MenuItem item, Wails.Net.Application.Windows.IWebviewWindowImpl? window) { }
    }
}
