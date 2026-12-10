using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Serilog;
using Windows.Devices.Radios;

namespace DynamicIsland;

// Feature modules: real audio (volume, mixer, waveform), Wi-Fi/Bluetooth, downloads, calendar,
// DWM live thumbnails, shelf tools (zip/convert), OCR + translate, UI modes.
public partial class MainWindow
{
    static readonly HttpClient _http = new();
    MMDeviceEnumerator? _enum;
    MMDevice? _dev;
    MMDeviceEnumerator? _micEnum;
    MMDevice? _micDevice;
    bool _gpuQueryRunning;
    DateTime _lastGpuQuery = DateTime.MinValue;
    double _gpuUsage;
    bool _gpuAvailable;
    readonly DispatcherTimer _wf = new() { Interval = TimeSpan.FromMilliseconds(16) };
    static readonly double[] SpectrumFrequencies = { 90, 180, 360, 720, 1440, 2880, 5760 };
    static readonly double[] SpectrumWindow = CreateSpectrumWindow(2048);
    readonly double[] _spectrumLevels = new double[7];
    readonly float[] _audioRing = new float[2048];
    readonly float[] _spectrumBuffer = new float[2048];
    readonly object _audioRingLock = new();
    int _audioWriteIndex, _audioSampleCount, _audioSampleRate = 48000;
    WasapiLoopbackCapture? _loopbackCapture;
    readonly Dictionary<string, (long Length, DateTime SampledAt)> _downloadSamples = new(StringComparer.OrdinalIgnoreCase);
    int _downloadScanRunning;
    DateTime _lastDownloadScan = DateTime.MinValue;
    readonly List<(string Name, long Length, double BytesPerSecond)> _downloads = new();
    string _dlText = "", _calText = "";
    List<(DateTime start, string title)> _events = new();
    private CancellationTokenSource? _fileOperationCancellation;
    private bool _fileOperationActive;
    private string _fileOperationName = string.Empty;
    private string _fileOperationDetail = string.Empty;
    private double _fileOperationPercent;
    private ProgressBar? _fileOperationProgressBar;
    private TextBlock? _fileOperationDetailText;

    private sealed record FileOperationStatus(string Detail, double Percent);

    void InitFeatures()
    {
        try
        {
            _enum = new MMDeviceEnumerator();
            _dev = _enum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _dev.AudioEndpointVolume.OnVolumeNotification += OnEndpointVolumeNotification;
        }
        catch (Exception ex) { Log.Warning(ex, "Audio endpoint initialization failed"); }
        try { _micEnum = new MMDeviceEnumerator(); _micDevice = _micEnum.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); } catch (Exception ex) { Log.Debug(ex, "Microphone endpoint is unavailable"); }
        _wf.Tick += (_, _) => UpdateWave();
        _ = LoadCalendarAsync();
    }

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        if (_isClosing) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing) return;
            _osdText = data.Muted ? "🔇 Muted" : $"🔊 {(int)Math.Round(data.MasterVolume * 100)}%";
            _osdUntil = DateTime.Now.AddMilliseconds(1500);
            Refresh();
        }));
    }

    void TickFeatures()
    {
        if (_secs % 10 == 0 && _enum != null)
        {
            try
            {
                var replacement = _enum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (_dev == null || !string.Equals(_dev.ID, replacement.ID, StringComparison.OrdinalIgnoreCase))
                {
                    if (_dev != null)
                    {
                        try { _dev.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
                        _dev.Dispose();
                    }
                    _dev = replacement;
                    try { _dev.AudioEndpointVolume.OnVolumeNotification += OnEndpointVolumeNotification; } catch (Exception ex) { Log.Debug(ex, "Could not subscribe to the new endpoint volume notifications"); }
                    if (_waveOn) { StopLoopbackCapture(); StartLoopbackCapture(); }
                    if (_tab == 6) RenderControlCenter();
                }
                else replacement.Dispose();
            }
            catch (Exception ex) { Log.Debug(ex, "Could not refresh the default audio endpoint"); }
        }
        ScanDownloads();
        UpdateCalendarText();
        if (_secs % 3600 == 0) _ = LoadCalendarAsync();
    }

    // ---------- Real audio spectrum: loopback capture + compact Goertzel bands ----------
    void StartLoopbackCapture()
    {
        if (_loopbackCapture != null) return;
        try
        {
            var capture = new WasapiLoopbackCapture();
            _audioSampleRate = capture.WaveFormat.SampleRate;
            capture.DataAvailable += OnLoopbackDataAvailable;
            capture.RecordingStopped += OnLoopbackRecordingStopped;
            _loopbackCapture = capture;
            capture.StartRecording();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Loopback audio spectrum capture could not start; endpoint peak meter will be used instead");
            StopLoopbackCapture();
        }
    }

    void StopLoopbackCapture()
    {
        var capture = _loopbackCapture;
        _loopbackCapture = null;
        if (capture == null) return;
        try { capture.DataAvailable -= OnLoopbackDataAvailable; } catch { }
        try { capture.RecordingStopped -= OnLoopbackRecordingStopped; } catch { }
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
        lock (_audioRingLock) { _audioSampleCount = 0; _audioWriteIndex = 0; Array.Clear(_audioRing); }
    }

    void OnLoopbackRecordingStopped(object? sender, NAudio.Wave.StoppedEventArgs e)
    {
        if (e.Exception != null && !_isClosing)
            Log.Debug(e.Exception, "Loopback audio capture stopped unexpectedly");
    }

    void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            var format = (sender as WasapiLoopbackCapture)?.WaveFormat;
            if (format == null || e.BytesRecorded <= 0) return;
            int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
            int frameSize = bytesPerSample * Math.Max(1, format.Channels);
            if (frameSize <= 0) return;

            // One short lock per WASAPI packet, rather than one lock per audio sample.
            lock (_audioRingLock)
            {
                for (int frame = 0; frame + frameSize <= e.BytesRecorded; frame += frameSize)
                {
                    double mixed = 0;
                    for (int channel = 0; channel < format.Channels; channel++)
                        mixed += ReadAudioSample(e.Buffer, frame + channel * bytesPerSample, format);
                    float sample = (float)Math.Clamp(mixed / Math.Max(1, format.Channels), -1.0, 1.0);
                    if (!float.IsFinite(sample)) sample = 0;
                    _audioRing[_audioWriteIndex] = sample;
                    _audioWriteIndex = (_audioWriteIndex + 1) % _audioRing.Length;
                    _audioSampleCount = Math.Min(_audioSampleCount + 1, _audioRing.Length);
                }
            }
        }
        catch (Exception ex) { Log.Debug(ex, "Could not decode captured audio samples"); }
    }

    static float ReadAudioSample(byte[] buffer, int offset, WaveFormat format)
    {
        return format.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat when format.BitsPerSample == 32 => BitConverter.ToSingle(buffer, offset),
            WaveFormatEncoding.Pcm when format.BitsPerSample == 8 => (buffer[offset] - 128) / 128f,
            WaveFormatEncoding.Pcm when format.BitsPerSample == 16 => BitConverter.ToInt16(buffer, offset) / 32768f,
            WaveFormatEncoding.Pcm when format.BitsPerSample == 24 => ReadPcm24(buffer, offset),
            WaveFormatEncoding.Pcm when format.BitsPerSample == 32 => BitConverter.ToInt32(buffer, offset) / 2147483648f,
            _ when format.BitsPerSample == 32 => BitConverter.ToSingle(buffer, offset),
            _ => 0f
        };
    }

    static float ReadPcm24(byte[] buffer, int offset)
    {
        int value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
        return value / 8388608f;
    }

    void UpdateWave()
    {
        if (!_waveOn || !_set.AudioMeterEnabled) return;
        var samples = _spectrumBuffer;
        int count;
        lock (_audioRingLock)
        {
            count = _audioSampleCount;
            int first = (_audioWriteIndex - count + _audioRing.Length) % _audioRing.Length;
            int pad = samples.Length - count;
            if (pad > 0) Array.Clear(samples, 0, pad);
            for (int i = 0; i < count; i++) samples[pad + i] = _audioRing[(first + i) % _audioRing.Length];
        }

        bool spectrumAvailable = _loopbackCapture != null && count >= 128;
        float peak = 0;
        if (!spectrumAvailable)
        {
            try { peak = _dev?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { }
        }

        int barIndex = 0;
        foreach (Rectangle rectangle in Wave.Children)
        {
            double target;
            if (spectrumAvailable && barIndex < SpectrumFrequencies.Length)
                target = CalculateFrequencyBand(samples, SpectrumFrequencies[barIndex], _audioSampleRate);
            else
                target = 0.12 + Math.Clamp(peak * (0.65 + 0.15 * barIndex), 0, 0.88);

            _spectrumLevels[barIndex] += (target - _spectrumLevels[barIndex]) * 0.42;
            if (rectangle.RenderTransform is ScaleTransform transform)
                transform.ScaleY = Math.Clamp(_spectrumLevels[barIndex], 0.12, 1.0);
            barIndex++;
        }
    }

    static double[] CreateSpectrumWindow(int sampleCount)
    {
        var window = new double[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (sampleCount - 1));
        return window;
    }

    static double CalculateFrequencyBand(float[] samples, double frequency, int sampleRate)
    {
        int n = samples.Length;
        if (sampleRate <= 0 || frequency >= sampleRate / 2.0) return 0.12;
        int k = (int)Math.Round(frequency * n / sampleRate);
        if (k < 1 || k >= n / 2) return 0.12;
        double omega = 2.0 * Math.PI * k / n;
        double coefficient = 2.0 * Math.Cos(omega);
        double q1 = 0, q2 = 0;
        for (int i = 0; i < n; i++)
        {
            double q0 = coefficient * q1 - q2 + samples[i] * SpectrumWindow[i];
            q2 = q1;
            q1 = q0;
        }
        double power = Math.Max(0, q1 * q1 + q2 * q2 - coefficient * q1 * q2);
        double amplitude = Math.Sqrt(power) * 2.0 / n;
        return 0.12 + Math.Clamp(amplitude * 4.2, 0, 0.88);
    }

    // ---------- Real system volume ----------
    void AdjustVolume(float d)
    {
        try
        {
            var v = _dev!.AudioEndpointVolume;
            float n = Math.Clamp(v.MasterVolumeLevelScalar + d, 0f, 1f);
            v.MasterVolumeLevelScalar = n;
            if (n > 0) v.Mute = false;
            _osdText = $"🔊 {(int)Math.Round(n * 100)}%";
        }
        catch { _osdText = "🔊 n/a"; }
        _osdUntil = DateTime.Now.AddSeconds(1.5);
        Refresh();
    }

    // ---------- Control Center: Wi-Fi, Bluetooth, master + per-app volume ----------
    void RenderControlCenter()
    {
        MixPanel.Children.Clear();
        MixPanel.Children.Add(new TextBlock { Text = "QUICK SETTINGS", Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 220, 218, 235)), FontSize = 10, FontWeight = FontWeights.Bold, Margin = new Thickness(3, 0, 0, 8) });

        var quick = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
        quick.Children.Add(MakeRadioToggle("Wi-Fi", RadioKind.WiFi));
        quick.Children.Add(MakeRadioToggle("Bluetooth", RadioKind.Bluetooth));
        var mic = new Button
        {
            Style = (Style)FindResource("Ico"), Width = 126, Height = 32, FontSize = 11,
            FontFamily = new FontFamily("Segoe UI"),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255)),
            Content = MicrophoneLabel(), ToolTip = "Mute or unmute the default microphone"
        };
        mic.Click += (_, _) => ToggleMicrophoneMute(mic);
        quick.Children.Add(mic);
        MixPanel.Children.Add(quick);

        var brightness = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        brightness.Children.Add(new TextBlock { Text = "Brightness", Foreground = Brushes.White, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Width = 90 });
        var dim = new Button { Content = "−", Width = 30, Height = 27, Margin = new Thickness(0, 0, 5, 0), Style = (Style)FindResource("Ico") };
        dim.Click += (_, _) => ChangeBrightness(-10);
        var bright = new Button { Content = "+", Width = 30, Height = 27, Style = (Style)FindResource("Ico") };
        bright.Click += (_, _) => ChangeBrightness(10);
        brightness.Children.Add(dim); brightness.Children.Add(bright);
        brightness.Children.Add(new TextBlock { Text = "Laptop internal displays; external monitors may not support this control.", Foreground = new SolidColorBrush(Color.FromArgb(0x88, 255, 255, 255)), FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        MixPanel.Children.Add(brightness);

        MixPanel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x25, 255, 255, 255)), Margin = new Thickness(0, 1, 0, 8) });
        MixPanel.Children.Add(new TextBlock { Text = "SOUND", Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 220, 218, 235)), FontSize = 10, FontWeight = FontWeights.Bold, Margin = new Thickness(3, 0, 0, 6) });
        try
        {
            if (_dev == null) return;
            var master = _dev.AudioEndpointVolume;
            MixPanel.Children.Add(MakeSlider("Output volume", master.MasterVolumeLevelScalar, v => { try { master.MasterVolumeLevelScalar = (float)v; } catch { } }));
            var sessions = _dev.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var ses = sessions[i];
                if (ses.State.ToString().Contains("Expired")) continue;
                string name;
                try { name = ses.GetProcessID == 0 ? "System sounds" : Process.GetProcessById((int)ses.GetProcessID).ProcessName; } catch { name = "App"; }
                var vol = ses.SimpleAudioVolume;
                MixPanel.Children.Add(MakeSlider(name, vol.Volume, v => { try { vol.Volume = (float)v; } catch { } }));
            }
        }
        catch (Exception ex) { Log.Debug(ex, "Could not enumerate output audio sessions"); }
    }

    string MicrophoneLabel()
    {
        try { return _micDevice == null ? "Mic unavailable" : _micDevice.AudioEndpointVolume.Mute ? "Mic muted" : "Mic on"; }
        catch { return "Mic unavailable"; }
    }

    void ToggleMicrophoneMute(Button button)
    {
        try
        {
            if (_micDevice == null && _micEnum != null)
                _micDevice = _micEnum.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            if (_micDevice == null) { button.Content = "Mic unavailable"; return; }
            _micDevice.AudioEndpointVolume.Mute = !_micDevice.AudioEndpointVolume.Mute;
            button.Content = MicrophoneLabel();
            Toast(_micDevice.AudioEndpointVolume.Mute ? "Microphone muted" : "Microphone unmuted");
        }
        catch (Exception ex) { Log.Warning(ex, "Could not toggle microphone mute"); button.Content = "Mic unavailable"; }
    }

    async Task UpdateGpuAsync()
    {
        if (_gpuQueryRunning || DateTime.Now - _lastGpuQuery < TimeSpan.FromSeconds(7)) return;
        _gpuQueryRunning = true;
        _lastGpuQuery = DateTime.Now;
        try
        {
            var result = await Task.Run(() =>
            {
                double? max = null;
                using var searcher = new ManagementObjectSearcher("root\\cimv2", "SELECT UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
                using var rows = searcher.Get();
                foreach (ManagementObject row in rows)
                {
                    try
                    {
                        if (row["UtilizationPercentage"] == null) continue;
                        var value = Convert.ToDouble(row["UtilizationPercentage"]);
                        max = Math.Max(max ?? 0, Math.Clamp(value, 0, 100));
                    }
                    finally { row.Dispose(); }
                }
                return max;
            });
            _gpuAvailable = result.HasValue;
            if (result.HasValue) _gpuUsage = result.Value;
            if (!_isClosing && _tab == 5)
            {
                SysGpu.Text = _gpuAvailable ? $"GPU  {_gpuUsage:0}%" : "GPU  Not available";
                GpuBar.Value = _gpuAvailable ? _gpuUsage : 0;
            }
        }
        catch (Exception ex)
        {
            _gpuAvailable = false;
            Log.Debug(ex, "GPU performance counter is unavailable on this system");
            if (!_isClosing && _tab == 5) { SysGpu.Text = "GPU  Not available"; GpuBar.Value = 0; }
        }
        finally { _gpuQueryRunning = false; }
    }

    FrameworkElement MakeSlider(string label, double value, Action<double> set)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var s = new Slider { Minimum = 0, Maximum = 1, Value = value, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(s, 1);
        s.ValueChanged += (_, e) => set(e.NewValue);
        g.Children.Add(s);
        return g;
    }

    Button MakeRadioToggle(string label, RadioKind kind)
    {
        var b = new Button { Style = (Style)FindResource("Ico"), Width = 120, Height = 30, FontFamily = new FontFamily("Segoe UI"), FontSize = 12, Content = label + " …", Background = new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255)) };
        b.Click += async (_, _) => await ToggleRadioAsync(kind, b, label);
        _ = ShowRadioStateAsync(kind, b, label);
        return b;
    }

    static async Task<List<Radio>> GetRadiosAsync(RadioKind kind)
    {
        var access = await Radio.RequestAccessAsync();
        if (access != RadioAccessStatus.Allowed) return new List<Radio>();
        var all = await Radio.GetRadiosAsync();
        return all.Where(r => r.Kind == kind).ToList();
    }

    async Task ShowRadioStateAsync(RadioKind kind, Button b, string label)
    {
        try { var l = await GetRadiosAsync(kind); b.Content = l.Count == 0 ? $"{label}: n/a" : $"{label}: {(l[0].State == RadioState.On ? "On" : "Off")}"; }
        catch { b.Content = $"{label}: n/a"; }
    }

    async Task ToggleRadioAsync(RadioKind kind, Button b, string label)
    {
        try { foreach (var r in await GetRadiosAsync(kind)) await r.SetStateAsync(r.State == RadioState.On ? RadioState.Off : RadioState.On); } catch { }
        await ShowRadioStateAsync(kind, b, label);
    }

    // ---------- Download activity (temporary files only; no invented percentages) ----------
    void ScanDownloads()
    {
        if (DateTime.UtcNow - _lastDownloadScan < TimeSpan.FromSeconds(5)) return;
        _lastDownloadScan = DateTime.UtcNow;
        if (!_set.DownloadMonitoringEnabled)
        {
            _downloads.Clear();
            _downloadSamples.Clear();
            _dlText = string.Empty;
            return;
        }
        _ = ScanDownloadsAsync();
    }

    private sealed record DownloadScanResult(
        Dictionary<string, (long Length, DateTime SampledAt)> Samples,
        List<(string Name, long Length, double BytesPerSecond)> Downloads);

    private async Task ScanDownloadsAsync()
    {
        if (Interlocked.Exchange(ref _downloadScanRunning, 1) != 0) return;
        try
        {
            var previous = new Dictionary<string, (long Length, DateTime SampledAt)>(_downloadSamples, StringComparer.OrdinalIgnoreCase);
            DateTime now = DateTime.UtcNow;
            DownloadScanResult result = await Task.Run(() => ScanDownloadsCore(previous, now)).ConfigureAwait(false);
            if (_isClosing || Dispatcher.HasShutdownStarted) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                if (!_set.DownloadMonitoringEnabled)
                {
                    _downloadSamples.Clear();
                    _downloads.Clear();
                    _dlText = string.Empty;
                    return;
                }
                _downloadSamples.Clear();
                foreach (var sample in result.Samples) _downloadSamples[sample.Key] = sample.Value;
                _downloads.Clear();
                _downloads.AddRange(result.Downloads);
                long total = 0;
                foreach (var item in _downloads)
                    total = total > long.MaxValue - item.Length ? long.MaxValue : total + item.Length;
                _dlText = _downloads.Count == 0 ? string.Empty : _downloads.Count == 1
                    ? $"⬇ {_downloads[0].Length / 1048576.0:0.0} MB · {FmtSpeed(_downloads[0].BytesPerSecond)}"
                    : $"⬇ {_downloads.Count} downloads · {total / 1048576.0:0.0} MB";
                if (_tab == 7 && _state == IslandState.Expanded) RenderDownloads();
            });
        }
        catch (Exception ex) { Log.Debug(ex, "Download scan failed"); }
        finally { Interlocked.Exchange(ref _downloadScanRunning, 0); }
    }

    private static DownloadScanResult ScanDownloadsCore(
        Dictionary<string, (long Length, DateTime SampledAt)> previousSamples,
        DateTime now)
    {
        var directory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(directory)) return new DownloadScanResult(
            new Dictionary<string, (long Length, DateTime SampledAt)>(StringComparer.OrdinalIgnoreCase), new());

        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var samples = new Dictionary<string, (long Length, DateTime SampledAt)>(StringComparer.OrdinalIgnoreCase);
        var current = new List<(string Name, long Length, double BytesPerSecond)>();
        var temporaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".crdownload", ".part", ".download", ".opdownload" };

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            string extension = System.IO.Path.GetExtension(file);
            if (!temporaryExtensions.Contains(extension)) continue;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || now - info.LastWriteTimeUtc > TimeSpan.FromHours(24)) continue;
                active.Add(file);
                double speed = 0;
                if (previousSamples.TryGetValue(file, out var previous))
                {
                    double seconds = Math.Max((now - previous.SampledAt).TotalSeconds, 0.1);
                    speed = Math.Max(0, info.Length - previous.Length) / seconds;
                }
                samples[file] = (info.Length, now);
                current.Add((System.IO.Path.GetFileName(file), info.Length, speed));
            }
            catch (Exception ex) { Log.Debug(ex, "Could not inspect temporary download file {File}", file); }
        }

        return new DownloadScanResult(samples,
            current.OrderByDescending(item => item.BytesPerSecond).ThenByDescending(item => item.Length).ToList());
    }

    void RenderDownloads()
    {
        ProgressPanel.Children.Clear();
        _fileOperationProgressBar = null;
        _fileOperationDetailText = null;
        if (_fileOperationActive)
        {
            var operationCard = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x28, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(12, 9, 12, 10),
                Margin = new Thickness(3, 2, 3, 10)
            };
            var operationLayout = new Grid();
            operationLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            operationLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            operationLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            operationLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            operationLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            operationLayout.Children.Add(new TextBlock { Text = _fileOperationName, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            var cancelOperation = new Button { Content = "Cancel", Style = (Style)FindResource("Ico"), Width = 62, Height = 27, FontSize = 10, Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            cancelOperation.Click += (_, _) => _fileOperationCancellation?.Cancel();
            Grid.SetColumn(cancelOperation, 1);
            operationLayout.Children.Add(cancelOperation);
            var operationBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Clamp(_fileOperationPercent, 0, 100), Height = 6, Margin = new Thickness(0, 9, 0, 5) };
            _fileOperationProgressBar = operationBar;
            Grid.SetRow(operationBar, 1);
            Grid.SetColumnSpan(operationBar, 2);
            operationLayout.Children.Add(operationBar);
            var operationDetail = new TextBlock { Text = _fileOperationDetail, FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 240, 242, 246)), TextTrimming = TextTrimming.CharacterEllipsis };
            _fileOperationDetailText = operationDetail;
            Grid.SetRow(operationDetail, 2);
            Grid.SetColumnSpan(operationDetail, 2);
            operationLayout.Children.Add(operationDetail);
            operationCard.Child = operationLayout;
            ProgressPanel.Children.Add(operationCard);
        }

        if (!_set.DownloadMonitoringEnabled)
        {
            if (!_fileOperationActive)
                ProgressPanel.Children.Add(new TextBlock { Text = "Download monitoring is disabled in Settings.", Foreground = Brushes.Gray, Margin = new Thickness(6, 10, 0, 0) });
            return;
        }
        if (_downloads.Count == 0)
        {
            if (!_fileOperationActive)
                ProgressPanel.Children.Add(new TextBlock { Text = "No active browser downloads detected.", Foreground = Brushes.Gray, Margin = new Thickness(6, 10, 0, 0) });
            return;
        }
        foreach (var item in _downloads)
        {
            var row = new Grid { Margin = new Thickness(4, 5, 6, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = item.Name, Foreground = Brushes.White, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            var detail = new TextBlock { Text = $"{item.Length / 1048576.0:0.0} MB · {FmtSpeed(item.BytesPerSecond)}", Foreground = new SolidColorBrush(Color.FromArgb(0x99, 255, 255, 255)), FontSize = 10, Margin = new Thickness(0, 3, 0, 0) };
            var stack = new StackPanel(); stack.Children.Add(name); stack.Children.Add(detail);
            row.Children.Add(stack);
            var open = new Button { Content = "Open folder", FontSize = 10, Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var fullPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", item.Name);
            open.Click += (_, _) => { try { Process.Start("explorer.exe", $"/select,\"{fullPath}\""); } catch (Exception ex) { Log.Debug(ex, "Could not open download folder"); } };
            Grid.SetColumn(open, 1); row.Children.Add(open);
            ProgressPanel.Children.Add(row);
            ProgressPanel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255)), Margin = new Thickness(4, 0, 4, 0) });
        }
        ProgressPanel.Children.Add(new TextBlock { Text = "Percent complete is unavailable for temporary files unless the browser exposes the total size. No percentage is estimated.", Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5, 8, 5, 0) });
    }

    // ---------- Calendar (ICS URL from settings.json) ----------
    async Task LoadCalendarAsync()
    {
        if (string.IsNullOrWhiteSpace(_set.IcsUrl))
        {
            _events.Clear();
            _calText = "";
            if (!_isClosing && _tab == 9) await Dispatcher.InvokeAsync(RenderCalendar);
            return;
        }
        try
        {
            var txt = await _http.GetStringAsync(_set.IcsUrl);
            txt = Regex.Replace(txt, @"\r?\n[ \t]", "");
            var list = new List<(DateTime start, string title)>();
            foreach (Match m in Regex.Matches(txt, @"BEGIN:VEVENT(.*?)END:VEVENT", RegexOptions.Singleline))
            {
                var body = m.Groups[1].Value;
                var ds = Regex.Match(body, @"DTSTART[^:\r\n]*:(\d{8}(?:T\d{6}Z?)?)");
                var sm = Regex.Match(body, @"SUMMARY[^:\r\n]*:([^\r\n]*)");
                if (!ds.Success) continue;
                DateTime dt;
                var value = ds.Groups[1].Value;
                if (value.Length == 8) dt = DateTime.ParseExact(value, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
                else if (value.EndsWith("Z", StringComparison.Ordinal))
                {
                    dt = DateTime.ParseExact(value[..^1], "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal).ToLocalTime();
                }
                else dt = DateTime.ParseExact(value, "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                var title = sm.Success ? sm.Groups[1].Value.Replace(@"\n", " ").Replace(@"\,", ",").Replace(@"\;", ";").Replace(@"\\", @"\") : "Event";
                list.Add((dt, title));
            }
            _events = list.OrderBy(x => x.start).ToList();
            if (!_isClosing && _tab == 9) await Dispatcher.InvokeAsync(RenderCalendar);
        }
        catch (Exception ex) { Log.Warning(ex, "Calendar feed could not be loaded"); }
    }

    void RenderCalendar()
    {
        if (CalendarEventsPanel == null) return;
        CalendarEventsPanel.Children.Clear();
        if (string.IsNullOrWhiteSpace(_set.IcsUrl))
        {
            CalendarEventsPanel.Children.Add(new TextBlock { Text = "No calendar connected yet. Add a private ICS URL in Settings to see upcoming events here.", Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 16, 10, 0) });
            return;
        }

        var upcoming = _events.Where(e => e.start > DateTime.Now.AddMinutes(-1)).OrderBy(e => e.start).Take(8).ToList();
        if (upcoming.Count == 0)
        {
            CalendarEventsPanel.Children.Add(new TextBlock { Text = "No upcoming events were found in the connected calendar.", Foreground = Brushes.Gray, FontSize = 12, Margin = new Thickness(10, 16, 10, 0) });
            return;
        }

        foreach (var item in upcoming)
        {
            var row = new Grid { Margin = new Thickness(2, 3, 2, 5), Background = new SolidColorBrush(Color.FromArgb(0x1B, 255, 255, 255)) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var when = new StackPanel { Margin = new Thickness(10, 8, 4, 8) };
            when.Children.Add(new TextBlock { Text = item.start.ToString("dd MMM"), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(205, 208, 216)) });
            when.Children.Add(new TextBlock { Text = item.start.ToString("h:mm tt"), FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 255, 255, 255)), Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(when);
            var title = new TextBlock { Text = item.title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 7, 10, 7) };
            Grid.SetColumn(title, 1); row.Children.Add(title);
            CalendarEventsPanel.Children.Add(row);
        }
    }

    void UpdateCalendarText()
    {
        var next = _events.Where(e => e.start > DateTime.Now.AddMinutes(-1)).OrderBy(e => e.start).FirstOrDefault();
        double mins = next.title == null ? 999 : (next.start - DateTime.Now).TotalMinutes;
        _calText = mins <= 15 ? $"📅 {next.title} · {(int)Math.Ceiling(Math.Max(mins, 0))}m" : "";
    }

    // ---------- Shelf tools: zip, convert image, show in folder ----------
    ContextMenu ShelfMenu(string f)
    {
        var m = new ContextMenu();
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => { try { act(); } catch (Exception ex) { Log.Warning(ex, "Shelf action failed for {File}", f); Toast("⚠ " + ex.Message); } };
            m.Items.Add(item);
        }
        void AddAsync(string header, Func<Task> act)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) =>
            {
                item.IsEnabled = false;
                try { await act(); }
                catch (OperationCanceledException) { Toast("Operation canceled"); }
                catch (Exception ex) { Log.Warning(ex, "Shelf action failed for {File}", f); Toast("⚠ " + ex.GetBaseException().Message); }
                finally { item.IsEnabled = true; }
            };
            m.Items.Add(item);
        }

        Add("Remove from shelf", () => { _shelf.Remove(f); RenderShelf(); });
        Add("Copy full path", () => Clipboard.SetText(f));
        Add("Show in folder", () => Process.Start("explorer.exe", $"/select,\"{f}\""));
        AddAsync("Compress to .zip", async () =>
        {
            string zipPath = await RunFileOperationAsync("Compressing files", (progress, token) =>
                Task.Run(() => CreateZipWithProgress(f, progress, token), token));
            if (!_shelf.Contains(zipPath, StringComparer.OrdinalIgnoreCase)) _shelf.Add(zipPath);
            RenderShelf();
            Toast("ZIP created");
        });

        if (string.Equals(System.IO.Path.GetExtension(f), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            AddAsync("Extract archive", async () =>
            {
                string target = await RunFileOperationAsync("Extracting archive", (progress, token) =>
                    Task.Run(() => ExtractZipWithProgress(f, progress, token), token));
                if (!_shelf.Contains(target, StringComparer.OrdinalIgnoreCase)) _shelf.Add(target);
                RenderShelf();
                Toast("Archive extracted");
            });
        }

        if (Regex.IsMatch(f, @"\.(png|jpe?g|bmp|gif|tiff?)$", RegexOptions.IgnoreCase))
        {
            AddAsync("Convert to PNG", async () => await ConvertImageAsync(f, "png"));
            AddAsync("Convert to JPG", async () => await ConvertImageAsync(f, "jpg"));
        }
        return m;
    }


    private async Task<T> RunFileOperationAsync<T>(
        string name,
        Func<IProgress<FileOperationStatus>, CancellationToken, Task<T>> operation)
    {
        if (_fileOperationActive)
            throw new InvalidOperationException("Another file operation is already running.");

        var cancellation = new CancellationTokenSource();
        _fileOperationCancellation = cancellation;
        _fileOperationActive = true;
        _fileOperationName = name;
        _fileOperationDetail = "Preparing…";
        _fileOperationPercent = 0;
        if (_tab == 7 && _state == IslandState.Expanded) RenderDownloads();
        Refresh();

        var progress = new Progress<FileOperationStatus>(status =>
        {
            if (_isClosing || !ReferenceEquals(_fileOperationCancellation, cancellation)) return;
            _fileOperationDetail = status.Detail;
            _fileOperationPercent = Math.Clamp(status.Percent, 0, 100);
            if (_tab == 7 && _state == IslandState.Expanded)
            {
                if (_fileOperationProgressBar == null || _fileOperationDetailText == null) RenderDownloads();
                else
                {
                    _fileOperationProgressBar.Value = _fileOperationPercent;
                    _fileOperationDetailText.Text = _fileOperationDetail;
                }
            }
            Refresh();
        });

        try { return await operation(progress, cancellation.Token); }
        finally
        {
            if (ReferenceEquals(_fileOperationCancellation, cancellation))
            {
                _fileOperationCancellation = null;
                _fileOperationActive = false;
                _fileOperationName = string.Empty;
                _fileOperationDetail = string.Empty;
                _fileOperationPercent = 0;
                cancellation.Dispose();
                if (!_isClosing && _tab == 7 && _state == IslandState.Expanded) RenderDownloads();
                if (!_isClosing) Refresh();
            }
        }
    }

    private static string CreateZipWithProgress(string source, IProgress<FileOperationStatus> progress, CancellationToken token)
    {
        bool isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source)) throw new FileNotFoundException("The source item no longer exists.", source);
        string trimmedSource = source.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string desiredZip;
        if (!isDirectory) desiredZip = source + ".zip";
        else if (string.IsNullOrWhiteSpace(trimmedSource) || trimmedSource.EndsWith(':'))
        {
            string driveName = (System.IO.Path.GetPathRoot(source) ?? "Archive").TrimEnd('\\', ':').Replace(":", string.Empty);
            desiredZip = System.IO.Path.Combine(System.IO.Path.GetPathRoot(source) ?? Environment.CurrentDirectory, driveName + ".zip");
        }
        else desiredZip = trimmedSource + ".zip";
        string zipPath = GetUniqueFilePath(desiredZip);
        string[] files;
        if (isDirectory)
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Compressing a folder that is itself a symbolic link or junction is not supported.");
            var enumeration = new System.IO.EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            files = Directory.EnumerateFiles(source, "*", enumeration).ToArray();
        }
        else files = new[] { source };
        long totalBytes = 0;
        foreach (string path in files)
        {
            token.ThrowIfCancellationRequested();
            long length = new FileInfo(path).Length;
            totalBytes = totalBytes > long.MaxValue - length ? long.MaxValue : totalBytes + length;
        }

        long copiedBytes = 0;
        int completedFiles = 0;
        DateTime lastReport = DateTime.MinValue;
        progress.Report(new FileOperationStatus($"0 of {files.Length} files", 0));
        try
        {
            using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                string entryName = isDirectory ? System.IO.Path.GetRelativePath(source, file) : System.IO.Path.GetFileName(file);
                var entry = archive.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Optimal);
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
                using var output = entry.Open();
                byte[] buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    copiedBytes += read;
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 200)
                    {
                        double percent = totalBytes > 0 ? copiedBytes * 100.0 / totalBytes : completedFiles * 100.0 / Math.Max(1, files.Length);
                        progress.Report(new FileOperationStatus($"{completedFiles + 1} of {files.Length} files · {FormatBytes(copiedBytes)}", percent));
                        lastReport = DateTime.UtcNow;
                    }
                }
                completedFiles++;
                double completedPercent = totalBytes > 0 ? copiedBytes * 100.0 / totalBytes : completedFiles * 100.0 / Math.Max(1, files.Length);
                progress.Report(new FileOperationStatus($"{completedFiles} of {files.Length} files · {FormatBytes(copiedBytes)}", completedPercent));
            }
            progress.Report(new FileOperationStatus($"Completed · {files.Length} file(s)", 100));
            return zipPath;
        }
        catch
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            throw;
        }
    }

    private static string ExtractZipWithProgress(string source, IProgress<FileOperationStatus> progress, CancellationToken token)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("The archive no longer exists.", source);
        string parent = System.IO.Path.GetDirectoryName(source) ?? Environment.CurrentDirectory;
        string desiredName = System.IO.Path.GetFileNameWithoutExtension(source) + "_extracted";
        string outputDirectory = GetUniqueDirectoryPath(parent, desiredName);
        Directory.CreateDirectory(outputDirectory);
        string root = System.IO.Path.GetFullPath(outputDirectory).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        try
        {
            using var archive = ZipFile.OpenRead(source);
            long totalBytes = 0;
            foreach (var entry in archive.Entries)
                totalBytes = totalBytes > long.MaxValue - entry.Length ? long.MaxValue : totalBytes + entry.Length;
            long extractedBytes = 0;
            int completedFiles = 0;
            var files = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)).ToList();
            DateTime lastReport = DateTime.MinValue;
            progress.Report(new FileOperationStatus($"0 of {files.Count} files", 0));

            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                string target = System.IO.Path.GetFullPath(System.IO.Path.Combine(outputDirectory, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The archive contains a path outside the extraction folder.");
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(target); continue; }
                string? directory = System.IO.Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using var input = entry.Open();
                using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    extractedBytes += read;
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 200)
                    {
                        double percent = totalBytes > 0 ? extractedBytes * 100.0 / totalBytes : completedFiles * 100.0 / Math.Max(1, files.Count);
                        progress.Report(new FileOperationStatus($"{completedFiles + 1} of {files.Count} files · {FormatBytes(extractedBytes)}", percent));
                        lastReport = DateTime.UtcNow;
                    }
                }
                completedFiles++;
                double completedPercent = totalBytes > 0 ? extractedBytes * 100.0 / totalBytes : completedFiles * 100.0 / Math.Max(1, files.Count);
                progress.Report(new FileOperationStatus($"{completedFiles} of {files.Count} files · {FormatBytes(extractedBytes)}", completedPercent));
            }
            progress.Report(new FileOperationStatus($"Completed · {completedFiles} file(s)", 100));
            return outputDirectory;
        }
        catch
        {
            try { Directory.Delete(outputDirectory, recursive: true); } catch { }
            throw;
        }
    }

    private static string GetUniqueFilePath(string desiredPath)
    {
        if (!File.Exists(desiredPath) && !Directory.Exists(desiredPath)) return desiredPath;
        string directory = System.IO.Path.GetDirectoryName(desiredPath) ?? Environment.CurrentDirectory;
        string name = System.IO.Path.GetFileNameWithoutExtension(desiredPath);
        string extension = System.IO.Path.GetExtension(desiredPath);
        for (int index = 2; index < 10000; index++)
        {
            string candidate = System.IO.Path.Combine(directory, $"{name} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException("Could not create a unique output filename.");
    }

    private static string GetUniqueDirectoryPath(string parent, string name)
    {
        string candidate = System.IO.Path.Combine(parent, name);
        if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        for (int index = 2; index < 10000; index++)
        {
            candidate = System.IO.Path.Combine(parent, $"{name} ({index})");
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        }
        throw new IOException("Could not create a unique extraction folder.");
    }

    private static string FormatBytes(long bytes) => bytes >= 1073741824
        ? $"{bytes / 1073741824.0:0.0} GB"
        : bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" : $"{bytes / 1024.0:0} KB";

    private async Task ConvertImageAsync(string file, string format)
    {
        string output = await Task.Run(() => ConvertImageCore(file, format));
        if (!_shelf.Contains(output, StringComparer.OrdinalIgnoreCase)) _shelf.Add(output);
        RenderShelf();
        Toast("Image converted");
    }

    private static string ConvertImageCore(string file, string format)
    {
        var source = BitmapFrame.Create(new Uri(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        if (source.CanFreeze) source.Freeze();
        BitmapEncoder encoder = format.Equals("png", StringComparison.OrdinalIgnoreCase)
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(source);
        var output = System.IO.Path.ChangeExtension(file, "." + format);
        if (string.Equals(output, file, StringComparison.OrdinalIgnoreCase))
            output = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, System.IO.Path.GetFileNameWithoutExtension(file) + "_converted." + format);
        using (var stream = File.Create(output)) encoder.Save(stream);
        return output;
    }

    void Toast(string text)
    {
        if (_isClosing) return;
        _osdText = text;
        _osdUntil = DateTime.Now.AddSeconds(2);
        Refresh();
    }

    // ---------- OCR + translation (Alt+Shift+O) ----------
    async void StartOcr()
    {
        try
        {
            var rect = await PickScreenRegionAsync();
            if (rect == null) return;
            var r = rect.Value;
            if (r.Width < 8 || r.Height < 8) return;
            using var bmp = new System.Drawing.Bitmap((int)r.Width, (int)r.Height);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen((int)r.X, (int)r.Y, 0, 0, bmp.Size);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;
            var dec = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ms.AsRandomAccessStream());
            using var sb = await dec.GetSoftwareBitmapAsync();
            var eng = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (eng == null) { Toast("OCR: no language pack"); return; }
            var res = await eng.RecognizeAsync(sb);
            var text = (res.Text ?? "").Trim();
            if (text.Length == 0) { Toast("OCR: no text found"); return; }
            try { Clipboard.SetText(text); } catch { }
            OpenSearch();
            ResultText.TextWrapping = TextWrapping.Wrap;
            ResultText.FontSize = 12;
            await Task.Delay(300);
            ResultText.Text = text + "\n\n…";
            ResultText.Text = text + "\n\n→ " + await TranslateAsync(text, _set.TargetLang);
        }
        catch (Exception ex) { Toast("OCR: " + ex.Message); }
    }

    async Task<string> TranslateAsync(string text, string lang)
    {
        try
        {
            var q = Uri.EscapeDataString(text.Length > 450 ? text[..450] : text);
            string pair = Regex.IsMatch(text, @"\p{IsArabic}") ? "ar|en" : $"en|{lang}";
            var json = await _http.GetStringAsync($"https://api.mymemory.translated.net/get?q={q}&langpair={pair}");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("responseData").GetProperty("translatedText").GetString() ?? "";
        }
        catch { return "(translation unavailable)"; }
    }

    Task<Rect?> PickScreenRegionAsync()
    {
        var tcs = new TaskCompletionSource<Rect?>();
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)),
            Topmost = true, ShowInTaskbar = false, Left = 0, Top = 0, Width = SystemParameters.PrimaryScreenWidth, Height = SystemParameters.PrimaryScreenHeight, Cursor = Cursors.Cross
        };
        var canvas = new Canvas(); w.Content = canvas;
        var box = new Rectangle { Stroke = Brushes.White, StrokeThickness = 1.5, Fill = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), Visibility = Visibility.Collapsed };
        canvas.Children.Add(box);
        Point? start = null;
        w.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(canvas); box.Visibility = Visibility.Visible; w.CaptureMouse(); };
        w.MouseMove += (_, e) =>
        {
            if (start == null) return;
            var p = e.GetPosition(canvas);
            Canvas.SetLeft(box, Math.Min(p.X, start.Value.X)); Canvas.SetTop(box, Math.Min(p.Y, start.Value.Y));
            box.Width = Math.Abs(p.X - start.Value.X); box.Height = Math.Abs(p.Y - start.Value.Y);
        };
        w.MouseLeftButtonUp += (_, e) =>
        {
            if (start == null) return;
            var r = new Rect(start.Value, e.GetPosition(canvas));
            w.ReleaseMouseCapture();
            tcs.TrySetResult(new Rect(r.X * dpi.DpiScaleX, r.Y * dpi.DpiScaleY, r.Width * dpi.DpiScaleX, r.Height * dpi.DpiScaleY));
            w.Close();
        };
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };
        w.Closed += (_, _) => tcs.TrySetResult(null);
        w.Show(); w.Activate();
        return tcs.Task;
    }

    // ---------- UI modes ----------
    void AddModeItems(ContextMenu menu)
    {
        foreach (var mode in new[] { "Minimal", "Activity", "Workspace", "ControlCenter" })
        {
            var mi = new MenuItem { Header = "Mode: " + mode, IsCheckable = true, IsChecked = _set.Mode == mode, Tag = mode };
            mi.Click += (_, _) =>
            {
                var previousMode = _set.Mode;
                _set.Mode = mode;
                try { _settingsStore.Save(_set); }
                catch (Exception ex)
                {
                    _set.Mode = previousMode;
                    Log.Warning(ex, "Could not save island mode");
                    Toast("Could not save mode setting");
                    return;
                }
                foreach (var item in menu.Items.OfType<MenuItem>().Where(x => x.IsCheckable)) item.IsChecked = (string?)item.Tag == mode;
                ApplyModeTab(); Refresh();
            };
            menu.Items.Add(mi);
        }
    }

    void ApplyModeTab()
    {
        if (_set.Mode == "Workspace") ShowTab(1);
        else if (_set.Mode == "ControlCenter") ShowTab(6);
        else ShowTab(0);
    }

}
