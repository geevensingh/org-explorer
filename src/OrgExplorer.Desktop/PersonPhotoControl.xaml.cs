using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OrgExplorer.Workflow;
using Microsoft.Win32;

namespace OrgExplorer.Desktop;

public partial class PersonPhotoControl : UserControl
{
    public PersonPhotoControl() => InitializeComponent();
    public event Action<string?>? PhotoEdited;
    internal FrameworkElement EditActions => Actions;
    public bool CanEdit
    {
        set
        {
            Actions.IsEnabled = value;
            Actions.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ChoosePhoto(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Local JPEG or PNG|*.jpg;*.jpeg;*.png", Title = "Choose a local Person photo" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) PhotoEdited?.Invoke(dialog.FileName);
    }

    private void ClearPhoto(object sender, RoutedEventArgs e) => PhotoEdited?.Invoke(null);

    public void Show(PersonPhoto? photo, string? name = null, string? initialsName = null)
    {
        PhotoImage.Source = null;
        PhotoImage.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
        var words = (initialsName ?? name)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        Placeholder.Text = words.Length == 0 ? "?" :
            string.Concat((words.Length == 1 ? words : new[] { words[0], words[^1] })
                .Select(word => StringInfo.GetNextTextElement(word))).ToUpperInvariant();
        AutomationProperties.SetName(Placeholder, $"No local photo. Initials: {Placeholder.Text}");
        Placeholder.ToolTip = name is null ? "No local photo" : $"No local photo for {name}";
        if (photo is null) return;
        using var stream = new MemoryStream(photo.Bytes.ToArray(), false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        // Crop inside a square drawing so automation bounds match the visible viewport.
        var drawing = new DrawingImage(new GeometryDrawing(
            new ImageBrush(image) { Stretch = Stretch.UniformToFill },
            null, new RectangleGeometry(new Rect(0, 0, 1, 1))));
        drawing.Freeze();
        PhotoImage.Source = drawing;
        AutomationProperties.SetName(PhotoImage, $"Local {photo.ContentType} photo: {image.PixelWidth} × {image.PixelHeight} pixels");
        Placeholder.Visibility = Visibility.Collapsed;
        PhotoImage.Visibility = Visibility.Visible;
    }
}
