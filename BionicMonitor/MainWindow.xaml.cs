using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace BionicMonitor;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true };
    private readonly List<(string Role, string Content)> _conversation = new();
    private string _logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "apps", "bionic", "server-logs");
    private bool _hardwareReady, _loadingModels, _sending, _metricsVisible = true;
    private long _sessionOutputTokens, _sessionPromptTokens;
    private CancellationTokenSource? _sendCts;

    public MainWindow()
    {
        InitializeComponent();
        try { _computer.Open(); _hardwareReady = true; } catch { }
        Loaded += async (_, _) =>
        {
            AddAssistant("Connected to your local workspace. Choose a model above and send a message to begin.");
            RefreshHardware(); RefreshLog(); _timer.Start();
            await LoadModelsAsync();
        };
        _timer.Tick += (_, _) => { RefreshHardware(); RefreshLog(); };
        Closed += (_, _) => { _timer.Stop(); _sendCts?.Cancel(); if (_hardwareReady) _computer.Close(); };
    }

    private void AddMessage(string role, string content, out TextBlock messageText)
    {
        bool user = role == "user";
        var body = new StackPanel { MaxWidth = 740, HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        body.Children.Add(new TextBlock { Text = user ? "You" : "Bionic", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = user ? Brushes.White : new SolidColorBrush(Color.FromRgb(230, 200, 92)), Margin = new Thickness(0, 0, 0, 7) });
        messageText = new TextBlock { Text = content, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(235, 235, 235)), TextWrapping = TextWrapping.Wrap, LineHeight = 23 };
        if (user)
            body.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(48, 48, 48)), CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 11, 16, 11), Child = messageText, MaxWidth = 650 });
        else body.Children.Add(messageText);
        MessagesPanel.Children.Add(new Border { Child = body, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 22) });
        ChatScroll.ScrollToEnd();
    }

    private void AddAssistant(string text) => AddMessage("assistant", text, out _);

    private async Task LoadModelsAsync()
    {
        _loadingModels = true;
        ModelSelector.Items.Clear();
        ConnectionText.Text = "Connecting…";
        try
        {
            using var response = await Http.GetAsync("http://localhost:1235/v1/models");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                    if (item.TryGetProperty("id", out var id) && id.GetString() is string model) ModelSelector.Items.Add(model);
            if (ModelSelector.Items.Count == 0) ModelSelector.Items.Add("default");
            ModelSelector.SelectedIndex = 0;
            ConnectionText.Text = "● Local server connected";
            ConnectionText.Foreground = new SolidColorBrush(Color.FromRgb(120, 190, 140));
            StatusText.Text = "Connected to Bionic"; StatusDot.Fill = new SolidColorBrush(Color.FromRgb(91, 190, 130));
        }
        catch (Exception ex)
        {
            ConnectionText.Text = "● Server unavailable";
            ConnectionText.Foreground = new SolidColorBrush(Color.FromRgb(220, 150, 110));
            StatusText.Text = "Could not connect to localhost:1235";
            AddAssistant("I couldn't reach Bionic at http://localhost:1235. Make sure Bionic is open and its local server is running.\n\n" + ex.Message);
        }
        finally { _loadingModels = false; }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();
    private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift) { e.Handled = true; await SendMessageAsync(); }
    }

    private async Task SendMessageAsync()
    {
        string prompt = MessageInput.Text.Trim();
        if (_sending || prompt.Length == 0) return;
        if (ModelSelector.SelectedItem is null) { AddAssistant("No model is selected. Check that Bionic is running."); return; }
        MessageInput.Clear();
        _conversation.Add(("user", prompt));
        AddMessage("user", prompt, out _);
        AddMessage("assistant", "", out var assistantText);
        _sending = true; SendButton.IsEnabled = false; SendButton.Content = "■";
        _sendCts = new CancellationTokenSource();
        var timer = Stopwatch.StartNew();
        var output = new StringBuilder();
        long? exactPrompt = null, exactCompletion = null;
        GenerationValue.Text = "…"; GenerationDetail.Text = "Receiving response"; LiveTokenCount.Text = "0";
        try
        {
            var payload = new
            {
                model = ModelSelector.SelectedItem.ToString(),
                messages = _conversation.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
                stream = true,
                stream_options = new { include_usage = true }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:1235/v1/chat/completions")
            { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _sendCts.Token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Bionic returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            await using var stream = await response.Content.ReadAsStreamAsync(_sendCts.Token);
            using var reader = new StreamReader(stream);
            while (!reader.EndOfStream && !_sendCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_sendCts.Token);
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") break;
                try
                {
                    using var chunk = JsonDocument.Parse(data);
                    var root = chunk.RootElement;
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        if (usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt64(out var pv)) exactPrompt = pv;
                        if (usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt64(out var cv)) exactCompletion = cv;
                    }
                    if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                        choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var part))
                    {
                        string piece = part.ValueKind == JsonValueKind.String ? part.GetString() ?? "" : "";
                        if (piece.Length == 0) continue;
                        output.Append(piece);
                        assistantText.Text = output.ToString();
                        ChatScroll.ScrollToEnd();
                        double seconds = Math.Max(0.05, timer.Elapsed.TotalSeconds);
                        long estimated = Math.Max(1, (long)Math.Ceiling(output.Length / 4.0));
                        double rate = estimated / seconds;
                        GenerationValue.Text = rate.ToString("0.0", CultureInfo.InvariantCulture);
                        GenerationDetail.Text = "Live estimate · tokens/sec";
                        LiveTokenCount.Text = estimated.ToString("N0") + " est.";
                        ChartInfo.Text = $"Streaming · approx. {rate:0.0} tok/s";
                    }
                }
                catch (JsonException) { }
            }
            timer.Stop();
            string answer = output.ToString();
            if (answer.Length == 0) answer = "(Empty response.)";
            _conversation.Add(("assistant", answer));
            if (exactCompletion.HasValue)
            {
                _sessionOutputTokens += exactCompletion.Value;
                LiveTokenCount.Text = exactCompletion.Value.ToString("N0");
                SessionTokens.Text = $"{_sessionOutputTokens:N0} generated tokens";
                double rate = timer.Elapsed.TotalSeconds > 0 ? exactCompletion.Value / timer.Elapsed.TotalSeconds : 0;
                GenerationValue.Text = rate.ToString("0.0", CultureInfo.InvariantCulture);
                GenerationDetail.Text = "Server-reported tokens · average speed";
                LastGeneration.Text = $"{exactCompletion.Value:N0} confirmed tokens · {rate:0.0} tok/s average";
            }
            else
            {
                long estimate = Math.Max(1, (long)Math.Ceiling(answer.Length / 4.0));
                _sessionOutputTokens += estimate;
                LiveTokenCount.Text = estimate.ToString("N0") + " est.";
                SessionTokens.Text = $"{_sessionOutputTokens:N0}+ generated tokens (estimated)";
                GenerationDetail.Text = "Estimated · server usage unavailable";
                LastGeneration.Text = $"{estimate:N0} estimated tokens · {timer.Elapsed.TotalSeconds:0.0}s";
            }
            if (exactPrompt.HasValue)
            {
                _sessionPromptTokens += exactPrompt.Value;
                SessionPromptTokens.Text = $"{_sessionPromptTokens:N0} prompt tokens";
                PromptDetail.Text = $"{exactPrompt.Value:N0} confirmed prompt tokens";
            }
            else PromptDetail.Text = "Exact prompt usage not supplied by server";
            StatusText.Text = exactCompletion.HasValue ? "Response complete · usage confirmed" : "Response complete · estimates shown";
        }
        catch (OperationCanceledException) { StatusText.Text = "Generation cancelled"; }
        catch (Exception ex)
        {
            assistantText.Text = "Couldn't complete the request.\n\n" + ex.Message;
            StatusText.Text = "Request failed"; StatusDot.Fill = new SolidColorBrush(Color.FromRgb(210, 130, 90));
        }
        finally
        {
            _sending = false; SendButton.IsEnabled = true; SendButton.Content = "↑";
            _sendCts?.Dispose(); _sendCts = null; MessageInput.Focus();
        }
    }

    private void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sending) return;
        _conversation.Clear(); MessagesPanel.Children.Clear();
        _sessionOutputTokens = 0; _sessionPromptTokens = 0;
        SessionTokens.Text = "0 generated tokens"; SessionPromptTokens.Text = "0 prompt tokens";
        LiveTokenCount.Text = "0"; GenerationValue.Text = "—"; GenerationDetail.Text = "Waiting for a response";
        PromptValue.Text = "—"; PromptDetail.Text = "Prompt tokens: —"; LastGeneration.Text = "No generation yet";
        AddAssistant("New conversation. Your messages are sent to your local Bionic server.");
        _ = LoadModelsAsync();
    }

    private void ModelSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingModels && ModelSelector.SelectedItem is not null) ConnectionText.Text = "● Local model selected";
    }

    private void ToggleMetrics_Click(object sender, RoutedEventArgs e)
    {
        _metricsVisible = !_metricsVisible;
        MetricsColumn.Width = _metricsVisible ? new GridLength(275) : new GridLength(0);
        MetricsPanel.Visibility = _metricsVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChooseLogButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select Bionic server-logs folder", InitialDirectory = Directory.Exists(_logFolder) ? _logFolder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (dialog.ShowDialog() == true) { _logFolder = dialog.FolderName; RefreshLog(); }
    }

    private void RefreshLog()
    {
        try
        {
            if (!Directory.Exists(_logFolder)) { LogPathText.Text = "Bionic log folder not found"; return; }
            var file = Directory.GetFiles(_logFolder, "*.log").Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (file is null) { LogPathText.Text = "Waiting for Bionic log"; return; }
            using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 1_500_000), SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            var log = sr.ReadToEnd();
            var matches = Regex.Matches(log, @"prompt eval time\s*=\s*([\d.]+)\s*ms\s*/\s*(\d+)\s*tokens\s*\(\s*([\d.]+)\s*tokens per second", RegexOptions.IgnoreCase);
            if (matches.Count > 0)
            {
                var m = matches[^1];
                PromptValue.Text = ParseDouble(m.Groups[3].Value).ToString("0.0", CultureInfo.InvariantCulture);
                PromptDetail.Text = $"Latest prompt: {ParseLong(m.Groups[2].Value):N0} tokens · Bionic log";
            }
            LogPathText.Text = file.Name;
        }
        catch { LogPathText.Text = "Bionic log unavailable"; }
    }

    private void RefreshHardware()
    {
        if (_hardwareReady)
            try { foreach (var h in _computer.Hardware) { h.Update(); UpdateSensors(h); } } catch { }
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
            foreach (ManagementObject item in searcher.Get())
            {
                double total = Convert.ToDouble(item["TotalVisibleMemorySize"], CultureInfo.InvariantCulture) * 1024;
                double free = Convert.ToDouble(item["FreePhysicalMemory"], CultureInfo.InvariantCulture) * 1024;
                double used = total - free;
                RamValue.Text = $"{(total > 0 ? used / total * 100 : 0):0} %";
                RamDetail.Text = $"{used / 1_073_741_824:0.0} / {total / 1_073_741_824:0.0} GB used";
            }
        }
        catch { RamValue.Text = "— %"; RamDetail.Text = "RAM sensor unavailable"; }
    }

    private void UpdateSensors(IHardware h)
    {
        foreach (var s in h.Sensors)
        {
            if (s.Value is not float v) continue;
            string n = (h.Name + " " + s.Name).ToLowerInvariant();
            if (h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel)
            {
                if (s.SensorType == SensorType.Load && (n.Contains("core") || n.Contains("gpu"))) GpuValue.Text = $"{v:0} %";
                if (s.SensorType == SensorType.Temperature && (n.Contains("core") || n.Contains("gpu"))) GpuDetail.Text = $"GPU temperature: {v:0} °C";
            }
            if (h.HardwareType == HardwareType.Cpu)
            {
                if (s.SensorType == SensorType.Load && n.Contains("total")) CpuValue.Text = $"{v:0}%";
                if (s.SensorType == SensorType.Temperature && (n.Contains("package") || n.Contains("tctl"))) CpuTempValue.Text = $"{v:0} °C";
            }
        }
        foreach (var sub in h.SubHardware) UpdateSensors(sub);
    }

    private static long ParseLong(string s) => long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static double ParseDouble(string s) => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
}