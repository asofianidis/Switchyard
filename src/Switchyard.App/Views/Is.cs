using Avalonia.Data.Converters;
using Switchyard.Core;
using Switchyard.Core.Git;

namespace Switchyard.App.Views;

public static class Is
{
    public static FuncValueConverter<ThreadStatus, bool> Working { get; } = new(s => s is ThreadStatus.Running or ThreadStatus.Starting);
    public static FuncValueConverter<ThreadStatus, bool> NeedsInput { get; } = new(s => s == ThreadStatus.NeedsInput);
    /// <summary>Whether two bindings give the same thing, for a mark beside what is chosen.</summary>
    public static FuncMultiValueConverter<object?, bool> Same { get; } = new(values => values.ToList() is [{ } a, { } b] && a.Equals(b));
    /// <summary>For counts that say nothing when they are zero.</summary>
    public static FuncValueConverter<int, bool> Some { get; } = new(count => count > 0);
    public static FuncValueConverter<ChangeKind, bool> Added { get; } = new(k => k is ChangeKind.Added or ChangeKind.Untracked);
    public static FuncValueConverter<ChangeKind, bool> Removed { get; } = new(k => k is ChangeKind.Deleted or ChangeKind.Conflicted);
    public static FuncValueConverter<ThreadStatus, bool> Failed { get; } = new(s => s == ThreadStatus.Failed);
}
