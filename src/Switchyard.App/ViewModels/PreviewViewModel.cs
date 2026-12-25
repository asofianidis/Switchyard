using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;

namespace Switchyard.App.ViewModels;

/// <summary>A web page beside the conversation, such as the app that the agent works on.</summary>
public sealed partial class PreviewViewModel(string dataFolder, Func<string, IEnumerable<string>> outputOf) : ObservableObject
{
    ThreadViewModel? _thread;

    public string DataFolder { get; } = dataFolder;
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial Uri? Page { get; set; }
    [ObservableProperty] public partial string? Problem { get; set; }

    /// <summary>Servers named in the terminals and by the agent.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> Found { get; set; } = [];

    public event Action? ReloadRequested;
    public event Action? BackRequested;

    public void Show(ThreadViewModel? thread)
    {
        _thread = thread;
        Problem = null;
        Address = thread?.Controller.Record.PreviewUrl ?? "";
        Page = WebAddress.Read(Address);
        Look();
    }

    [RelayCommand]
    public void Look()
    {
        if (_thread is not { } thread) { Found = []; return; }
        var said = thread.Controller.Snapshot().Entries.TakeLast(200).Reverse().Select(e => e.Tool?.Output ?? e.Text);
        List<string> found = [.. outputOf(thread.Controller.WorkingDirectory).Concat(said).SelectMany(WebAddress.FindLocal).Distinct().Take(5)];
        if (!found.SequenceEqual(Found)) Found = found;
    }

    [RelayCommand] void Open(string address) { Address = address; Go(); }

    [RelayCommand]
    void Go()
    {
        if (Address.Trim().Length == 0) { (Page, Problem) = (null, null); Remember(null); return; }
        if (WebAddress.Read(Address) is not { } page) { Problem = "That is not a web address."; return; }
        Problem = null;
        Address = page.ToString();
        Remember(Address);
        if (page == Page) ReloadRequested?.Invoke();
        else Page = page;
    }

    [RelayCommand] void Reload() { Problem = null; if (Page is not null) ReloadRequested?.Invoke(); }
    [RelayCommand] void Back() => BackRequested?.Invoke();
    [RelayCommand] void OpenInBrowser() => Platform.OpenLink(WebAddress.Read(Address)?.ToString());

    /// <summary>The page moved on by itself, or did not load.</summary>
    public void Arrived(Uri? page, bool ok)
    {
        if (page?.Scheme is not ("http" or "https")) return;
        Address = page.ToString();
        if (ok) Remember(Address);
        Problem = ok ? null : $"{page.Authority} did not answer. Is the server running?";
    }

    void Remember(string? address)
    {
        if (_thread is null || _thread.Controller.Record.PreviewUrl == address) return;
        _thread.Controller.SetPreview(address);
    }
}
