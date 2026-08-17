using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;

namespace RawForgeUI;

public class CrFile : INotifyPropertyChanged
{
    private BitmapImage? _thumbnail;

    public required string FileName { get; init; }
    public required string FullPath  { get; init; }
    public bool AlreadyDenoised { get; init; }

    public Visibility DenoiseTagVisibility =>
        AlreadyDenoised ? Visibility.Visible : Visibility.Collapsed;

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
