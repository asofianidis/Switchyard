using CommunityToolkit.Mvvm.ComponentModel;
using Switchyard.Core.Terminal;

namespace Switchyard.App.ViewModels;

public sealed partial class TerminalTab(TerminalSession session, int number) : ObservableObject
{
    public TerminalSession Session { get; } = session;
    public int Number { get; } = number;
    public string Name => $"Shell {Number}";
    [ObservableProperty] public partial bool IsCurrent { get; set; }
}
