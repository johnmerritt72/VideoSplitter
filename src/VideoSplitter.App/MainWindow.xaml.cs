using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VideoSplitter.Core;

namespace VideoSplitter;

public partial class MainWindow : Window
{
    private const string VideoFilter =
        "Video files|*.mp4;*.mov;*.m4v;*.mkv;*.avi;*.webm;*.wmv;*.mxf;*.ts;*.mts;*.m2ts;*.mpg;*.mpeg;*.flv|All files|*.*";

    private readonly ObservableCollection<ClipRow> _rows = [];
    private FFmpegTools? _tools;
    private VideoAnalysis? _analysis;
    private List<Clip> _clips = [];
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _outputFolderIsAuto = true;
    private bool _settingOutputFolder;

    public MainWindow()
    {
        InitializeComponent();
        ClipList.ItemsSource = _rows;
    }

    // ------------------------------------------------------------------ lifecycle

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateThresholdText();
        _tools = FFmpegTools.Locate();
        if (_tools == null)
        {
            SummaryText.Text = "FFmpeg was not found. " + FFmpegTools.InstallHint;
            AppendLog("FFmpeg not found. " + FFmpegTools.InstallHint);
        }
        else
        {
            AppendLog($"Using {_tools.FFmpegPath}");
        }
        UpdateButtons();

        // Allow "VideoSplitter.exe <file>" and drag-onto-exe.
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]))
            _ = LoadVideoAsync(args[1]);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;
        var answer = MessageBox.Show(this, "A job is still running. Stop it and exit?", "Video Splitter",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) _cts?.Cancel(); // kills ffmpeg synchronously
        else e.Cancel = true;
    }

    // ------------------------------------------------------------------ input / output selection

    private async void BrowseVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose the video to split", Filter = VideoFilter };
        var current = VideoPathBox.Text.Trim();
        if (File.Exists(current)) dlg.InitialDirectory = Path.GetDirectoryName(current);
        if (dlg.ShowDialog(this) == true)
            await LoadVideoAsync(dlg.FileName);
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose where to save the clips" };
        var current = OutputPathBox.Text.Trim();
        if (Directory.Exists(current)) dlg.InitialDirectory = current;
        else if (File.Exists(VideoPathBox.Text.Trim())) dlg.InitialDirectory = Path.GetDirectoryName(VideoPathBox.Text.Trim());
        if (dlg.ShowDialog(this) == true)
        {
            SetOutputFolder(dlg.FolderName, isAuto: false);
            UpdateButtons();
        }
    }

    private void OutputPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingOutputFolder) return;
        _outputFolderIsAuto = string.IsNullOrWhiteSpace(OutputPathBox.Text);
        UpdateButtons();
    }

    private void SetOutputFolder(string path, bool isAuto)
    {
        _settingOutputFolder = true;
        OutputPathBox.Text = path;
        _settingOutputFolder = false;
        _outputFolderIsAuto = isAuto;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_busy || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        var path = paths[0];
        if (Directory.Exists(path))
        {
            SetOutputFolder(path, isAuto: false);
            UpdateButtons();
        }
        else if (File.Exists(path))
        {
            await LoadVideoAsync(path);
        }
    }

    private async Task LoadVideoAsync(string path)
    {
        if (_busy) return;
        VideoPathBox.Text = path;
        if (_outputFolderIsAuto)
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            SetOutputFolder(Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_clips"), isAuto: true);
        }
        await AnalyzeAsync();
    }

    // ------------------------------------------------------------------ detect

    private async void Detect_Click(object sender, RoutedEventArgs e) => await AnalyzeAsync();

    private async Task<bool> AnalyzeAsync()
    {
        if (!EnsureTools()) return false;
        var path = VideoPathBox.Text.Trim().Trim('"');
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "Choose a video file first.", "Video Splitter", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        _analysis = null;
        _clips = [];
        _rows.Clear();
        SummaryText.Text = "Analyzing…";

        using var cts = BeginJob();
        try
        {
            AppendLog($"--- Analyzing {path}");
            var analyzer = new VideoAnalyzer(_tools!);
            _analysis = await analyzer.AnalyzeAsync(path, new Progress<ProgressInfo>(ShowProgress), new Progress<string>(AppendLog), cts.Token);
            ShowProgress(new ProgressInfo("Analysis complete", 1));
            return true;
        }
        catch (OperationCanceledException)
        {
            ShowProgress(new ProgressInfo("Cancelled", 0));
            SummaryText.Text = "Analysis cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            ShowProgress(new ProgressInfo("Analysis failed", 0));
            SummaryText.Text = "Analysis failed. See the log for details.";
            AppendLog("ERROR: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Analysis failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            EndJob();
            RebuildClips();
        }
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateThresholdText();
        if (!_busy) RebuildClips();
    }

    private void UpdateThresholdText() =>
        ThresholdValueText.Text = ThresholdSlider.Value.ToString("0.00", CultureInfo.CurrentCulture);

    private SplitOptions CurrentOptions()
    {
        if (!double.TryParse(MinClipBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var minLen) &&
            !double.TryParse(MinClipBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out minLen))
            minLen = 0.5;
        return new SplitOptions(
            Threshold: Math.Round(ThresholdSlider.Value, 2),
            MinClipSeconds: Math.Clamp(minLen, 0, 3600),
            ForceReencode: ForceReencodeBox.IsChecked == true,
            SkipBlackClips: SkipBlackBox.IsChecked == true);
    }

    private void RebuildClips()
    {
        _rows.Clear();
        if (_analysis == null)
        {
            _clips = [];
            UpdateButtons();
            return;
        }

        _clips = ClipPlanner.BuildClips(_analysis, CurrentOptions());
        foreach (var c in _clips) _rows.Add(new ClipRow(c));

        var exported = _clips.Where(c => !c.Skipped).ToList();
        int lossless = exported.Count(c => c.Method == ClipMethod.Lossless);
        int reencode = exported.Count - lossless;
        int skipped = _clips.Count - exported.Count;

        var parts = new List<string> { $"{exported.Count} clip{(exported.Count == 1 ? "" : "s")} to export" };
        if (lossless > 0) parts.Add($"{lossless} lossless copy");
        if (reencode > 0) parts.Add($"{reencode} re-encoded to MP4");
        if (skipped > 0) parts.Add($"{skipped} black gap{(skipped == 1 ? "" : "s")} skipped");
        string summary = string.Join(" · ", parts) + ".";

        if (reencode > 0 && !CurrentOptions().ForceReencode)
            summary += " Clips whose cuts don't fall on keyframes can't be copied losslessly, so they are re-encoded frame-accurately at high quality (H.264 CRF 16).";
        SummaryText.Text = summary;
        UpdateButtons();
    }

    // ------------------------------------------------------------------ split

    private async void Split_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureTools()) return;
        var path = VideoPathBox.Text.Trim().Trim('"');
        if (_analysis == null || !string.Equals(_analysis.Video.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            if (!await AnalyzeAsync()) return;
        }
        if (_analysis == null) return;

        var outDir = OutputPathBox.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(outDir))
        {
            MessageBox.Show(this, "Choose an output folder first.", "Video Splitter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            outDir = Path.GetFullPath(outDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The output folder is not valid: {ex.Message}", "Video Splitter", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Fresh plan so per-clip methods are reset (an earlier export may have changed a fallback clip's method).
        RebuildClips();
        var clips = _clips;
        var analysis = _analysis;
        if (!clips.Any(c => !c.Skipped))
        {
            MessageBox.Show(this, "There are no clips to export.", "Video Splitter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var existing = clips.Where(c => !c.Skipped)
            .Select(c => ClipExporter.GetOutputPath(analysis, c, clips, outDir))
            .Where(File.Exists).ToList();
        if (existing.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"{existing.Count} file(s) already exist in the output folder, for example:\n{Path.GetFileName(existing[0])}\n\nOverwrite them?",
                "Video Splitter", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        using var cts = BeginJob();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            AppendLog($"--- Exporting to {outDir}");
            var clipStatus = new Progress<ClipStatus>(s =>
            {
                var row = _rows.FirstOrDefault(r => r.Number == s.Number);
                if (row != null) { row.Status = s.Status; row.Method = s.Method; }
            });
            var exporter = new ClipExporter(_tools!);
            await exporter.ExportAsync(analysis, clips, outDir,
                new Progress<ProgressInfo>(ShowProgress), clipStatus, new Progress<string>(AppendLog), cts.Token);

            int count = clips.Count(c => !c.Skipped);
            ShowProgress(new ProgressInfo($"Done: {count} clip{(count == 1 ? "" : "s")} in {stopwatch.Elapsed:m\\:ss}", 1));
            AppendLog($"Finished in {stopwatch.Elapsed:m\\:ss}.");
            OpenFolderButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            ShowProgress(new ProgressInfo("Cancelled", 0));
            AppendLog("Export cancelled.");
        }
        catch (Exception ex)
        {
            ShowProgress(new ProgressInfo("Export failed", 0));
            AppendLog("ERROR: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndJob();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Cancelling…";
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = OutputPathBox.Text.Trim().Trim('"');
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = false });
        else
            MessageBox.Show(this, "The output folder doesn't exist yet.", "Video Splitter", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ helpers

    private bool EnsureTools()
    {
        _tools ??= FFmpegTools.Locate();
        if (_tools != null) return true;
        MessageBox.Show(this, "FFmpeg was not found.\n\n" + FFmpegTools.InstallHint, "Video Splitter",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private CancellationTokenSource BeginJob()
    {
        _busy = true;
        _cts = new CancellationTokenSource();
        UpdateButtons();
        return _cts;
    }

    private void EndJob()
    {
        _busy = false;
        _cts = null;
        Progress.IsIndeterminate = false;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool idle = !_busy;
        BrowseVideoButton.IsEnabled = idle;
        BrowseOutputButton.IsEnabled = idle;
        VideoPathBox.IsEnabled = idle;
        OutputPathBox.IsEnabled = idle;
        ThresholdSlider.IsEnabled = idle;
        MinClipBox.IsEnabled = idle;
        ForceReencodeBox.IsEnabled = idle;
        SkipBlackBox.IsEnabled = idle;
        DetectButton.IsEnabled = idle && !string.IsNullOrWhiteSpace(VideoPathBox.Text);
        SplitButton.IsEnabled = idle && !string.IsNullOrWhiteSpace(VideoPathBox.Text) && !string.IsNullOrWhiteSpace(OutputPathBox.Text);
        CancelButton.IsEnabled = _busy;
        OpenFolderButton.IsEnabled = idle && Directory.Exists(OutputPathBox.Text.Trim().Trim('"'));
    }

    private void ShowProgress(ProgressInfo p)
    {
        StatusText.Text = p.Status;
        if (p.Fraction is double f)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = f;
        }
        else
        {
            Progress.IsIndeterminate = true;
        }
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        if (LogBox.LineCount > 2000)
            LogBox.Text = LogBox.Text[(LogBox.Text.Length / 2)..];
        LogBox.ScrollToEnd();
    }
}

/// <summary>One row of the clip list.</summary>
public sealed class ClipRow(Clip clip) : INotifyPropertyChanged
{
    private string _status = clip.Skipped ? "Will be skipped (black)" : "";
    private ClipMethod _method = clip.Method;

    public int Number { get; } = clip.Number;
    public string StartText { get; } = TimeFormat.Format(clip.Start);
    public string EndText { get; } = TimeFormat.Format(clip.End);
    public string DurationText { get; } = TimeFormat.Format(clip.Duration);
    public int Frames { get; } = clip.FrameCount;
    public bool Skipped { get; } = clip.Skipped;

    public ClipMethod Method
    {
        get => _method;
        set { if (_method != value) { _method = value; OnPropertyChanged(); OnPropertyChanged(nameof(MethodText)); } }
    }

    public string MethodText => Skipped
        ? "— (black gap)"
        : Method == ClipMethod.Lossless ? "Lossless copy" : "Re-encode (MP4)";

    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
