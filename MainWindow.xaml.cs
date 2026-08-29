using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace RawForgeUI;

public record ModelInfo(string Name, string Description);

public partial class MainWindow : Window
{
    private const string RootFolder = @"C:\Fotos Import";
    private const string DenoiseFolder = "Denoised";

    private static readonly ModelInfo[] Models =
    [
        new("TreeNetDenoiseHeavy",     "Heavy denoise — best quality (Bayer)"),
        new("TreeNetDenoise",           "Standard denoise (Bayer)"),
        new("TreeNetDenoiseLight",      "Light denoise — faster (Bayer)"),
        new("TreeNetDenoiseSuperLight", "Super light — fastest (Bayer)"),
        new("Deblur",                  "Deblur (Bayer)"),
        new("DeepSharpen",             "Deep sharpen (Bayer)"),
        new("TreeNetDenoiseXTrans",    "Denoise — XTrans / Fujifilm"),
        new("RestormerXTrans",         "Restormer — XTrans / Fujifilm"),
        new("JDD256",                  "Joint Demosaic & Denoise 256 px"),
        new("JDD",                     "Joint Demosaic & Denoise 768 px"),
    ];

    private readonly ObservableCollection<CrFile> _queue = [];
    private bool _isRunning;

    public MainWindow()
    {
        InitializeComponent();
        SelectedFileList.ItemsSource = _queue;
        _queue.CollectionChanged += (_, _) => UpdateQueueCount();
        InitOptions();
        LoadFolders();
    }

    private void InitOptions()
    {
        ModelCombo.ItemsSource = Models;
        ModelCombo.SelectedIndex = 0;

        TileSizeCombo.ItemsSource = new[] { 128, 256, 512, 1024 };
        TileSizeCombo.SelectedItem = 256;

        TileOverlapCombo.ItemsSource = new[] { 0.10, 0.25, 0.50 };
        TileOverlapCombo.SelectedItem = 0.25;

        DeviceCombo.ItemsSource = new[] { "(auto)", "cuda", "cpu", "mps" };
        DeviceCombo.SelectedIndex = 0;
    }

    // ── Folder loading ────────────────────────────────────────────────────────

    private void LoadFolders()
    {
        if (!Directory.Exists(RootFolder))
        {
            AppendLog($"Root folder not found: {RootFolder}");
            return;
        }

        var dirs = Directory.GetDirectories(RootFolder)
            .Select(d => new DirectoryInfo(d))
            .OrderByDescending(d => d.Name)
            .ToList();

        FolderList.ItemsSource = dirs;
        FolderList.DisplayMemberPath = "Name";
    }

    // ── File list / thumbnails ────────────────────────────────────────────────

    private async void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FolderList.SelectedItem is not DirectoryInfo dir) return;

        FileList.ItemsSource = null;
        FileCountText.Text = string.Empty;

        var files = await Task.Run(() => ScanFolder(dir.FullName));
        FileList.ItemsSource = files;
        FileCountText.Text = $"({files.Count})";

        foreach (var file in files)
            _ = LoadThumbnailAsync(file);
    }

    private static List<CrFile> ScanFolder(string folder)
    {
        return Directory
            .EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".CR3", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                var baseName = Path.GetFileNameWithoutExtension(f);
                var denoisedDng = Path.Combine(folder, DenoiseFolder, baseName + ".dng");
                return new CrFile
                {
                    FileName = Path.GetFileName(f),
                    FullPath = f,
                    AlreadyDenoised = File.Exists(denoisedDng)
                };
            })
            .ToList();
    }

    private async Task LoadThumbnailAsync(CrFile file)
    {
        var dir = Path.GetDirectoryName(file.FullPath)!;
        var baseName = Path.GetFileNameWithoutExtension(file.FullPath);

        string? jpgPath = null;
        foreach (var ext in new[] { ".jpg", ".JPG", ".jpeg", ".JPEG" })
        {
            var candidate = Path.Combine(dir, baseName + ext);
            if (File.Exists(candidate)) { jpgPath = candidate; break; }
        }
        if (jpgPath == null) return;

        try
        {
            // Read file bytes on background thread to avoid blocking UI
            var bytes = await Task.Run(() => File.ReadAllBytes(jpgPath));

            // BitmapImage must be created on UI thread
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = new System.IO.MemoryStream(bytes);
            bitmap.DecodePixelWidth = 210;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();

            file.Thumbnail = bitmap;
        }
        catch { /* thumbnail unavailable — placeholder shown */ }
    }

    // ── Queue management ──────────────────────────────────────────────────────

    private void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (CrFile file in FileList.SelectedItems)
            if (!_queue.Contains(file))
                _queue.Add(file);
    }

    private void AddAll_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.ItemsSource is not List<CrFile> files) return;
        foreach (var file in files)
            if (!_queue.Contains(file))
                _queue.Add(file);
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var toRemove = SelectedFileList.SelectedItems.Cast<CrFile>().ToList();
        foreach (var file in toRemove)
            _queue.Remove(file);
    }

    private void ClearQueue_Click(object sender, RoutedEventArgs e) => _queue.Clear();

    private void UpdateQueueCount() =>
        QueueCountText.Text = _queue.Count > 0 ? $"({_queue.Count})" : string.Empty;

    // ── Denoise ───────────────────────────────────────────────────────────────

    private async void StartDenoise_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _queue.Count == 0) return;

        var rawForge = FindRawForge();
        if (rawForge == null)
        {
            AppendLog("ERROR: rawforge.exe not found. Checked PATH and common Python Scripts folders.");
            return;
        }

        _isRunning = true;
        SetControlsEnabled(false);
        LogBox.Clear();
        ProgressBar.Minimum = 0;
        ProgressBar.Maximum = _queue.Count;
        ProgressBar.Value = 0;
        ProgressBar.Visibility = Visibility.Visible;

        var snapshot = _queue.ToList();
        int done = 0, failed = 0;

        for (int i = 0; i < snapshot.Count; i++)
        {
            var file = snapshot[i];
            var outputPath = BuildOutputPath(file.FullPath);
            StatusText.Text = $"Processing {file.FileName} …";

            bool ok = await RunRawForgeAsync(rawForge, file.FullPath, outputPath);
            if (ok) done++; else failed++;

            ProgressBar.Value++;

            // Cool-down: wait if GPU is too hot before starting the next file
            if (i < snapshot.Count - 1)
                await WaitForGpuCooldownAsync(maxTempC: 85, targetTempC: 80);
        }

        StatusText.Text = failed == 0
            ? $"Done — {done} file(s) denoised."
            : $"Done — {done} OK, {failed} failed.";

        AppendLog($"\n─── Finished: {done} succeeded, {failed} failed ───");
        ProgressBar.Visibility = Visibility.Collapsed;
        _isRunning = false;
        SetControlsEnabled(true);

        // Refresh file list to update "already denoised" badges
        if (FolderList.SelectedItem is DirectoryInfo dir)
        {
            var refreshed = await Task.Run(() => ScanFolder(dir.FullName));
            FileList.ItemsSource = refreshed;
            FileCountText.Text = $"({refreshed.Count})";
            foreach (var f in refreshed) _ = LoadThumbnailAsync(f);
        }
    }

    private static string BuildOutputPath(string inputPath)
    {
        var dir = Path.GetDirectoryName(inputPath)!;
        var outDir = Path.Combine(dir, DenoiseFolder);
        Directory.CreateDirectory(outDir);
        return Path.Combine(outDir, Path.GetFileNameWithoutExtension(inputPath) + ".dng");
    }

    private string BuildArgs(string input, string output)
    {
        var model = (ModelCombo.SelectedItem as ModelInfo)?.Name ?? "TreeNetDenoiseHeavy";
        var sb = new StringBuilder();
        sb.Append($"{model} \"{input}\" \"{output}\"");

        if (CfaCheck.IsChecked == true)          sb.Append(" --cfa");
        if (ClipHighlightsCheck.IsChecked == true) sb.Append(" --clip_highlights");
        if (AffineCheck.IsChecked == true)         sb.Append(" --affine");
        if (OnnxCheck.IsChecked == true)           sb.Append(" --onnx");

        double lumi = LumiSlider.Value;
        if (lumi > 0) sb.Append($" --lumi {lumi:F2}");

        double chroma = ChromaSlider.Value;
        if (chroma > 0) sb.Append($" --chroma {chroma:F2}");

        if (TileSizeCombo.SelectedItem is int tileSize && tileSize != 256)
            sb.Append($" --tile_size {tileSize}");

        if (TileOverlapCombo.SelectedItem is double overlap && Math.Abs(overlap - 0.25) > 0.001)
            sb.Append($" --tile_overlap {overlap:F2}");

        if (DeviceCombo.SelectedItem is string device && device != "(auto)")
            sb.Append($" --device {device}");

        var cond = ConditioningBox.Text.Trim();
        if (cond.Length > 0) sb.Append($" --conditioning {cond}");

        return sb.ToString();
    }

    private async Task<bool> RunRawForgeAsync(string rawForgePath, string input, string output)
    {
        var args = BuildArgs(input, output);
        AppendLog($"\n> rawforge {args}");

        var psi = new ProcessStartInfo(rawForgePath, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();

            // Read both streams concurrently; \r is handled as an in-place line update.
            await Task.WhenAll(
                ReadStreamAsync(process.StandardOutput),
                ReadStreamAsync(process.StandardError));

            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                AppendLog($"✓ Done → {Path.GetFileName(output)}");

                // Copy EXIF metadata from source CR3 to output DNG (if enabled)
                if (CopyExifCheck.IsChecked == true)
                {
                    bool exifCopied = await ExifHelper.CopyExifAsync(input, output);
                    if (exifCopied)
                        AppendLog("✓ EXIF copied to DNG");
                    else
                        AppendLog("⚠ Could not copy EXIF (exiftool not found — metadata will be missing)");
                }
            }
            else
                AppendLog($"✗ rawforge exited with code {process.ExitCode}");

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            AppendLog($"✗ Failed to start rawforge: {ex.Message}");
            return false;
        }
    }

    /// Reads a stream character-by-character so that \r overwrites the last log line
    /// instead of starting a new one (matches terminal progress-bar behaviour).
    private async Task ReadStreamAsync(StreamReader reader)
    {
        var buf = new char[256];
        var line = new System.Text.StringBuilder();
        bool lastWasCR = false;

        while (true)
        {
            int n = await reader.ReadAsync(buf, 0, buf.Length);
            if (n == 0) break;

            for (int i = 0; i < n; i++)
            {
                char c = buf[i];
                if (c == '\r')
                {
                    var text = line.ToString();
                    line.Clear();
                    lastWasCR = true;
                    await Dispatcher.InvokeAsync(() => UpdateLastLogLine(text));
                }
                else if (c == '\n')
                {
                    if (!lastWasCR)          // bare \n — flush buffer into last line first
                    {
                        var text = line.ToString();
                        line.Clear();
                        await Dispatcher.InvokeAsync(() => UpdateLastLogLine(text));
                    }
                    lastWasCR = false;
                    await Dispatcher.InvokeAsync(() => { LogBox.AppendText("\n"); LogBox.ScrollToEnd(); });
                }
                else
                {
                    lastWasCR = false;
                    line.Append(c);
                }
            }
        }

        if (line.Length > 0)
        {
            var text = line.ToString();
            await Dispatcher.InvokeAsync(() => { UpdateLastLogLine(text); LogBox.AppendText("\n"); LogBox.ScrollToEnd(); });
        }
    }

    /// Replaces the text on the last line of the log without appending a newline.
    private void UpdateLastLogLine(string text)
    {
        int lastNL = LogBox.Text.LastIndexOf('\n');
        int start  = lastNL < 0 ? 0 : lastNL + 1;
        int length = LogBox.Text.Length - start;
        LogBox.Select(start, length);
        LogBox.SelectedText = text;
        LogBox.ScrollToEnd();
    }

    // ── GPU temperature ────────────────────────────────────────────────────────

    /// Returns GPU temperature in °C via nvidia-smi, or null if unavailable.
    private static async Task<int?> GetGpuTemperatureCAsync()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi",
                "--query-gpu=temperature.gpu --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi)!;
            var line = await p.StandardOutput.ReadLineAsync();
            await p.WaitForExitAsync();
            return int.TryParse(line?.Trim(), out int t) ? t : null;
        }
        catch { return null; }
    }

    /// Waits until GPU temperature drops below targetTempC when it exceeds maxTempC.
    private async Task WaitForGpuCooldownAsync(int maxTempC, int targetTempC)
    {
        int? temp = await GetGpuTemperatureCAsync();
        if (temp == null || temp <= maxTempC)
        {
            AppendLog($"GPU {temp}°C < {maxTempC}°C…");
            return;
        } 

        AppendLog($"⚠ GPU {temp}°C > {maxTempC}°C — cooling down…");
        while (true)
        {
            await Task.Delay(5_000);
            temp = await GetGpuTemperatureCAsync();
            if (temp == null) break;
            StatusText.Text = $"Cooling down… GPU {temp}°C (waiting for ≤{targetTempC}°C)";
            AppendLog($"  GPU {temp}°C");
            if (temp <= targetTempC) break;
        }
        AppendLog($"  GPU cooled — continuing.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string? FindRawForge()
    {
        // 1. Check PATH
        var pathDirs = Environment.GetEnvironmentVariable("PATH")?.Split(';')
                       ?? Array.Empty<string>();
        foreach (var dir in pathDirs)
        {
            var full = Path.Combine(dir.Trim(), "rawforge.exe");
            if (File.Exists(full)) return full;
        }

        // 2. Common Python Scripts locations
        var user = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            Path.Combine(user,     @"Python\Python312\Scripts\rawforge.exe"),
            Path.Combine(user,     @"Python\Python313\Scripts\rawforge.exe"),
            Path.Combine(user,     @"Python\Python311\Scripts\rawforge.exe"),
            Path.Combine(localApp, @"Programs\Python\Python312\Scripts\rawforge.exe"),
            Path.Combine(localApp, @"Programs\Python\Python313\Scripts\rawforge.exe"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private void AppendLog(string text)
    {
        LogBox.AppendText(text + "\n");
        LogBox.ScrollToEnd();
    }

    private void SetControlsEnabled(bool enabled)
    {
        StartButton.IsEnabled = enabled;
        FolderList.IsEnabled = enabled;
        FileList.IsEnabled = enabled;
    }
}
