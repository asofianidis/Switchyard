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

    async Task LoadAsync() => Preview = !Switchyard.Core.Providers.Prompt.IsImage(Path) ? null : await Task.Run(() =>
    {
        try
        {
            using var file = File.OpenRead(Path);
            return Bitmap.DecodeToHeight(file, 320);
        }
        catch (Exception) { return null; } // Decoders throw many kinds; the name is shown instead.
    });

    /// <summary>Reads an image and makes it smaller if it is higher than that. Null when it is gone or unreadable.</summary>
    public static Bitmap? Read(string path, int height)
    {
        try
        {
            using var file = File.OpenRead(path);
            var full = new Bitmap(file);
            if (full.PixelSize.Height <= height) return full;
            using (full) return full.CreateScaledBitmap(new Avalonia.PixelSize(Math.Max(1, (int)((long)full.PixelSize.Width * height / full.PixelSize.Height)), height));
        }
        catch (Exception) { return null; } // Decoders throw many kinds.
    }

    /// <summary>Other files are only shown in their folder, because opening one could run it.</summary>
    [RelayCommand]
    void Open()
    {
        if (Switchyard.Core.Providers.Prompt.IsImage(Path)) Platform.OpenImage(Path);
        else if (System.IO.Path.GetDirectoryName(Path) is { } folder) Platform.OpenFolder(folder);
    }
}
