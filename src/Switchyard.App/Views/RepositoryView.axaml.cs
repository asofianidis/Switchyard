using Avalonia.Controls;
using Switchyard.App.ViewModels;

namespace Switchyard.App.Views;

public sealed partial class RepositoryView : UserControl
{
    public RepositoryView() => InitializeComponent();

    /// <summary>The keyboard is in the file that is open.</summary>
    public bool IsEditing => Editor.IsKeyboardFocusWithin;

    void PickList_Opened(object? sender, EventArgs e) => (DataContext as RepositoryViewModel)?.LoadChoicesCommand.Execute(null);
}
