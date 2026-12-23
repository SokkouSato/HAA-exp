using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Haa.Wpf.Views.Controls;

public partial class ImagePreviewDialog : Window
{
    public ImagePreviewDialog(ImageSource image, string title)
    {
        InitializeComponent();
        Title = string.IsNullOrWhiteSpace(title) ? "步骤截图" : title;
        PreviewImage.Source = image;
        Loaded += (_, _) =>
        {
            CloseButton.Focus();
            Keyboard.Focus(CloseButton);
        };
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    internal bool HandlePreviewKey(Key key)
    {
        if (key != Key.Escape)
            return false;

        Close();
        return true;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePreviewKey(e.Key))
            e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
