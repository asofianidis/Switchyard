using Avalonia.Data.Converters;
using Switchyard.Core;

namespace Switchyard.App.Views;

public static class Is
{
    public static FuncValueConverter<ThreadStatus, bool> Working { get; } = new(s => s is ThreadStatus.Running or ThreadStatus.Starting);
    public static FuncValueConverter<ThreadStatus, bool> NeedsInput { get; } = new(s => s == ThreadStatus.NeedsInput);
    public static FuncValueConverter<ThreadStatus, bool> Failed { get; } = new(s => s == ThreadStatus.Failed);
}
