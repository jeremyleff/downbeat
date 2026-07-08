using System.Windows;
using Microsoft.Web.WebView2.Wpf;

namespace ShowApp;

/// <summary>
/// A hidden, off-screen window whose sole job is to host the WebView used to
/// capture HTML slide thumbnails. Lives at (-10000,-10000) so it renders (a
/// WebView only paints its airspace surface when visible) but is never seen.
/// </summary>
public partial class ThumbCaptureWindow : Window
{
    public ThumbCaptureWindow()
    {
        InitializeComponent();
    }

    public WebView2 WebView => CaptureView;
}
