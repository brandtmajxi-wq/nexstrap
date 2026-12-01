using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Nexstrap.Views;

/// <summary>Small, click-through dev telemetry display; FPS is shown by Roblox's own Shift+F5 overlay.</summary>
public partial class PerformanceOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x8000000;

    public PerformanceOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(handle, GwlExStyle, GetWindowLongPtr(handle, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate);
        };
        Loaded += (_, _) => Position();
        SystemParameters.StaticPropertyChanged += (_, _) => Dispatcher.BeginInvoke(Position);
    }

    public void SetReadings(double cpu, double? gpu, double? cpuTemp, double? gpuTemp)
    {
        CpuText.Text = $"CPU  {cpu:0}%  ·  {Temperature(cpuTemp)}";
        GpuText.Text = $"GPU  {Percent(gpu)}  ·  {Temperature(gpuTemp)}";
    }

    private void Position()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 16;
        Top = area.Top + 48;
    }

    private static string Percent(double? value) => value.HasValue ? $"{value.Value:0}%" : "—";
    private static string Temperature(double? value) => value.HasValue ? $"{value.Value:0}°C" : "—°C";

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
}
