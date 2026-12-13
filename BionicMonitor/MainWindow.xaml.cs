using System.Diagnostics;
using System.Globalization;
using System.IO;
using Path = System.IO.Path;
using System.Management;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace BionicMonitor;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true };
    private readonly List<double> _history = new();
    private string _logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "apps", "bionic", "server-logs");
    private string? _activeLog;
    private long _lastGeneratedTokens;
    private long _lastPromptTokens;
    private double _generationSpeed;
    private double _promptSpeed;
    private DateTime _lastLogWrite = DateTime.MinValue;
    private bool _hardwareReady;

    public MainWindow()
    {
        InitializeComponent();
        try { _computer.Open(); _hardwareReady = true; } catch { }
        Loaded += (_, _) => { RefreshLog(); _timer.Start(); };
        _timer.Tick += (_, _) => { RefreshLog(); RefreshHardware(); };
        Closed += (_, _) => { _timer.Stop(); if (_hardwareReady) _computer.Close(); };
        SizeChanged += (_, _) => DrawChart();
    }

    private void ChooseLogButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select Bionic server-logs folder", InitialDirectory = Directory.Exists(_logFolder) ? _logFolder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (dialog.ShowDialog() == true) { _logFolder = dialog.FolderName; _activeLog = null; RefreshLog(); }
    }

    private void RefreshLog()
    {
        try
        {
            if (!Directory.Exists(_logFolder))
            {
                StatusText.Text = "Log folder not found";
                LogPathText.Text = _logFolder;
                return;
            }

            var newest = Directory.GetFiles(_logFolder, "*.log", SearchOption.TopDirectoryOnly)
                .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (newest is null)
            {
                StatusText.Text = "Waiting for a Bionic log file";
                LogPathText.Text = _logFolder;
                return;
            }

            _activeLog = newest.FullName;
            var text = ReadTail(_activeLog, 1_500_000);
            var promptMatches = Regex.Matches(text, @"prompt eval time\s*=\s*([\d.]+)\s*ms\s*/\s*(\d+)\s*tokens\s*\(\s*([\d.]+)\s*tokens per second", RegexOptions.IgnoreCase);
            var genMatches = Regex.Matches(text, @"(?<!prompt )eval time\s*=\s*([\d.]+)\s*ms\s*/\s*(\d+)\s*tokens\s*\(\s*([\d.]+)\s*tokens per second", RegexOptions.IgnoreCase);

            if (promptMatches.Count > 0)
            {
                var m = promptMatches[^1];
                _lastPromptTokens = ParseLong(m.Groups[2].Value);
                _promptSpeed = ParseDouble(m.Groups[3].Value);
                PromptValue.Text = _promptSpeed.ToString("0.0", CultureInfo.InvariantCulture);
                PromptDetail.Text = $"Prompt tokens: {_lastPromptTokens:N0}";
                SessionPromptTokens.Text = _lastPromptTokens.ToString("N0");
            }
            if (genMatches.Count > 0)
            {
                var m = genMatches[^1];
                _lastGeneratedTokens = ParseLong(m.Groups[2].Value);
                _generationSpeed = ParseDouble(m.Groups[3].Value);
                GenerationValue.Text = _generationSpeed.ToString("0.0", CultureInfo.InvariantCulture);
                GenerationDetail.Text = $"Tokens generated: {_lastGeneratedTokens:N0}";
                SessionTokens.Text = _lastGeneratedTokens.ToString("N0");
                LastGeneration.Text = $"{_lastGeneratedTokens:N0} tokens at {_generationSpeed:0.0} tok/s";
                ChartInfo.Text = $"Latest: {_generationSpeed:0.0} tok/s";
                if (newest.LastWriteTimeUtc != _lastLogWrite)
                {
                    _history.Add(_generationSpeed);
                    if (_history.Count > 90) _history.RemoveAt(0);
                    _lastLogWrite = newest.LastWriteTimeUtc;
                    DrawChart();
                }
            }

            StatusText.Text = "Connected to Bionic log";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(91, 190, 130));
            LogPathText.Text = Path.GetFileName(_activeLog);
            UpdatedText.Text = $"Updated {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Unable to read log";
            LogPathText.Text = ex.Message;
        }
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void RefreshHardware()
    {
        if (_hardwareReady)
        {
            try
            {
                foreach (var hardware in _computer.Hardware)
                {
                    hardware.Update();
                    UpdateSensors(hardware);
                }
            }
            catch { }
        }
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
            foreach (ManagementObject item in searcher.Get())
            {
                var total = Convert.ToDouble(item["TotalVisibleMemorySize"], CultureInfo.InvariantCulture) * 1024;
                var free = Convert.ToDouble(item["FreePhysicalMemory"], CultureInfo.InvariantCulture) * 1024;
                var used = total - free;
                var percent = total > 0 ? used / total * 100 : 0;
                RamValue.Text = percent.ToString("0", CultureInfo.InvariantCulture);
                RamDetail.Text = $"{used / 1_073_741_824:0.0} / {total / 1_073_741_824:0.0} GB used";
            }
        }
        catch { RamValue.Text = "—"; RamDetail.Text = "RAM sensor unavailable"; }
    }

    private void UpdateSensors(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors)
        {
            if (sensor.Value is not float value) continue;
            var name = (hardware.Name + " " + sensor.Name).ToLowerInvariant();
            if (hardware.HardwareType == HardwareType.GpuAmd || hardware.HardwareType == HardwareType.GpuNvidia || hardware.HardwareType == HardwareType.GpuIntel)
            {
                if (sensor.SensorType == SensorType.Load && (name.Contains("core") || name.Contains("gpu"))) GpuValue.Text = value.ToString("0", CultureInfo.InvariantCulture);
                if (sensor.SensorType == SensorType.Temperature && (name.Contains("core") || name.Contains("gpu"))) GpuDetail.Text = $"GPU temperature: {value:0} °C";
            }
            if (hardware.HardwareType == HardwareType.Cpu)
            {
                if (sensor.SensorType == SensorType.Load && name.Contains("total")) CpuValue.Text = $"{value:0}%";
                if (sensor.SensorType == SensorType.Temperature && (name.Contains("package") || name.Contains("tctl"))) CpuTempValue.Text = $"{value:0} °C";
            }
        }
        foreach (var sub in hardware.SubHardware) UpdateSensors(sub);
    }

    private void DrawChart()
    {
        if (ChartCanvas is null) return;
        ChartCanvas.Children.Clear();
        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;
        if (width < 20 || height < 20 || _history.Count < 2) return;
        for (int i = 1; i <= 3; i++)
        {
            var y = height * i / 4;
            var grid = new Line { X1 = 0, X2 = width, Y1 = y, Y2 = y, Stroke = new SolidColorBrush(Color.FromRgb(49, 55, 67)), StrokeThickness = 1 };
            ChartCanvas.Children.Add(grid);
        }
        var max = Math.Max(10, _history.Max() * 1.15);
        var points = new PointCollection();
        for (int i = 0; i < _history.Count; i++)
        {
            var x = i * width / Math.Max(1, _history.Count - 1);
            var y = height - (_history[i] / max * height);
            points.Add(new Point(x, y));
        }
        ChartCanvas.Children.Add(new Polyline { Points = points, Stroke = (Brush)FindResource("AccentBrush"), StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round });
    }

    private static long ParseLong(string s) => long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static double ParseDouble(string s) => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
}