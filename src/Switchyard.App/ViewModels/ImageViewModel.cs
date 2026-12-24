using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Switchyard.App.ViewModels;

/// <summary>An image on disk with a small preview, which stays empty when the file is gone or unreadable.</summary>
public partial class ImageViewModel : ObservableObject
{
    public ImageViewModel(string path)
    {
        Path = path;
        _ = LoadAsync();
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    [ObservableProperty] public partial Bitmap? Preview { get; set; }

    async Task LoadAsync() => Preview = await Task.Run(() =>
    {
        try
        {
            using var file = File.OpenRead(Path);
            return Bitmap.DecodeToHeight(file, 320);
        }
        catch (Exception) { return null; } // Decoders throw many kinds; the name is shown instead.
    });

    [RelayCommand] void Open() => Platform.OpenImage(Path);
}
