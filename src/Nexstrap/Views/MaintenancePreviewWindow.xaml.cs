using System.Windows;

namespace Nexstrap.Views;

/// <summary>Local-only preview of the public maintenance screen; never changes the global downtime state.</summary>
public partial class MaintenancePreviewWindow : Window
{
    public MaintenancePreviewWindow(string message)
    {
        InitializeComponent();
        MessageText.Text = string.IsNullOrWhiteSpace(message) ? "We’ll be back soon. Thanks for your patience." : message;
    }
}
