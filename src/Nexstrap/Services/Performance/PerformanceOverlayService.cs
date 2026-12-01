using System.Diagnostics;
using System.Management;
using LibreHardwareMonitor.Hardware;
using Microsoft.Extensions.Logging;
using Nexstrap.Services.Configuration;
using Nexstrap.Services.Roblox;
using Nexstrap.Views;

namespace Nexstrap.Services.Performance;

/// <summary>Dev-only, read-only telemetry over Roblox. Hardware sensors may be unavailable without elevated access.</summary>
public sealed class PerformanceOverlayService : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IRobloxSessionService _session;
    private readonly ILogger<PerformanceOverlayService> _logger;
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private PerformanceOverlayWindow? _window;
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true };
    private DateTime _lastSampleUtc;
    private TimeSpan _lastCpu;
    private int _lastPid;
    private bool _hardwareOpened;

    public PerformanceOverlayService(ISettingsService settings, IRobloxSessionService session, ILogger<PerformanceOverlayService> logger)
    {
        _settings = settings;
        _session = session;
        _logger = logger;
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _session.Changed += SessionChanged;
    }

    public void Start()
    {
        _timer.Start();
        _ = RefreshAsync();
    }

    private void SessionChanged(object? sender, EventArgs e) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _ = RefreshAsync());

    private async Task RefreshAsync()
    {
        var active = _session.IsActive && _settings.Current.Launcher.ShowPerformanceOverlay;
        if (!active)
        {
            _window?.Hide();
            return;
        }

        var sample = await Task.Run(Sample);
        if (sample is null || !_session.IsActive || !_settings.Current.Launcher.ShowPerformanceOverlay) return;
        _window ??= new PerformanceOverlayWindow();
        _window.SetReadings(sample.CpuPercent, sample.GpuPercent, sample.CpuTemperature, sample.GpuTemperature);
        if (!_window.IsVisible) _window.Show();
    }

    private Telemetry? Sample()
    {
        try
        {
            var process = Process.GetProcessesByName("RobloxPlayerBeta")
                .OrderByDescending(p => { try { return p.StartTime; } catch { return DateTime.MinValue; } })
                .FirstOrDefault();
            if (process is null) return null;
            using (process)
            {
                var now = DateTime.UtcNow;
                var cpu = process.TotalProcessorTime;
                double cpuPercent = 0;
                if (_lastPid == process.Id && _lastSampleUtc != default)
                {
                    var elapsed = (now - _lastSampleUtc).TotalMilliseconds;
                    if (elapsed > 0) cpuPercent = Math.Clamp((cpu - _lastCpu).TotalMilliseconds / (elapsed * Environment.ProcessorCount) * 100, 0, 100);
                }
                _lastPid = process.Id;
                _lastCpu = cpu;
                _lastSampleUtc = now;
                var gpu = ReadGpu(process.Id);
                var (cpuTemp, gpuTemp) = ReadTemperatures();
                return new Telemetry(cpuPercent, gpu, cpuTemp, gpuTemp);
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not sample dev overlay telemetry"); return null; }
    }

    private double? ReadGpu(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\cimv2",
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
            var values = new List<double>();
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var name = item["Name"]?.ToString() ?? "";
                    if (name.Contains($"pid_{pid}_", StringComparison.OrdinalIgnoreCase)
                        && name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(item["UtilizationPercentage"]?.ToString(), out var value)) values.Add(value);
                }
            }
            return values.Count == 0 ? null : Math.Clamp(values.Max(), 0, 100);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "GPU usage counter unavailable"); return null; }
    }

    private (double? Cpu, double? Gpu) ReadTemperatures()
    {
        try
        {
            if (!_hardwareOpened) { _computer.Open(); _hardwareOpened = true; }
            double? cpu = null, gpu = null;
            foreach (var hardware in _computer.Hardware)
            {
                hardware.Update();
                foreach (var sub in hardware.SubHardware) sub.Update();
                var temperature = hardware.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
                    .Select(s => (double)s.Value!.Value).DefaultIfEmpty().Max();
                if (temperature <= 0) continue;
                if (hardware.HardwareType is HardwareType.Cpu) cpu = temperature;
                if (hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel) gpu = temperature;
            }
            return (cpu, gpu);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Temperature sensors unavailable"); return (null, null); }
    }

    public void Dispose()
    {
        _timer.Stop();
        _session.Changed -= SessionChanged;
        _window?.Close();
        if (_hardwareOpened) _computer.Close();
    }

    private sealed record Telemetry(double CpuPercent, double? GpuPercent, double? CpuTemperature, double? GpuTemperature);
}
