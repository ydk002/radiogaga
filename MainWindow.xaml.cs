using System;
using System.IO;
using System.Net;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RadioPlayer
{
    public partial class MainWindow : Window
    {
        private DispatcherTimer _visualTimer;
        private Random _rnd = new Random();
        private CancellationTokenSource _metadataCts;

        public MainWindow()
        {
            InitializeComponent();
            VolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
            Player.Volume = VolumeSlider.Value;

            SetupVisualizer();
        }

        private void PlayBtn_Click(object sender, RoutedEventArgs e)
        {
            var url = UrlTextBox.Text.Trim();
            if (string.IsNullOrEmpty(url)) { MessageBox.Show("Enter stream URL"); return; }

            try
            {
                // Start MediaElement playback
                Player.Source = new Uri(url);
                Player.Play();

                // Start metadata fetching (ICY)
                _metadataCts?.Cancel();
                _metadataCts = new CancellationTokenSource();
                Task.Run(() => FetchIcyMetadataLoopAsync(url, _metadataCts.Token));

                // Start visualizer placeholder (unless user wants real visualizer)
                _visualTimer.Start();
                MetadataText.Text = "Connecting...";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not play: " + ex.Message);
            }
        }

        private void StopBtn_Click(object sender, RoutedEventArgs e)
        {
            Player.Stop();
            _metadataCts?.Cancel();
            _visualTimer.Stop();
            MetadataText.Text = "(stopped)";
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (Player != null) Player.Volume = e.NewValue;
        }

        #region Visualizer (placeholder)

        private void SetupVisualizer()
        {
            // Build 32 bars
            var canvas = VisualizerCanvas;
            canvas.Children.Clear();
            int bars = 32;
            double spacing = 4;
            double widthPer = (canvas.Width > 0 ? canvas.Width : 700) / bars;
            for (int i = 0; i < bars; i++)
            {
                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = Math.Max(6, widthPer - spacing),
                    Height = 10,
                    Fill = System.Windows.Media.Brushes.LimeGreen,
                    RadiusX = 2,
                    RadiusY = 2
                };
                Canvas.SetLeft(rect, i * widthPer + spacing / 2);
                Canvas.SetTop(rect, canvas.Height - rect.Height - 8);
                canvas.Children.Add(rect);
            }

            _visualTimer = new DispatcherTimer();
            _visualTimer.Interval = TimeSpan.FromMilliseconds(80);
            _visualTimer.Tick += VisualTimer_Tick;
        }

        private void VisualTimer_Tick(object sender, EventArgs e)
        {
            if (RealVisualizerCheckbox.IsChecked == true)
            {
                // Placeholder note: real visualizer requires capturing audio samples (see notes below)
                // If NAudio integration is added, replace this with FFT-driven bar heights.
            }

            // Simple animated bars (beats)
            int i = 0;
            foreach (var child in VisualizerCanvas.Children)
            {
                if (child is System.Windows.Shapes.Rectangle rect)
                {
                    double newH = 10 + _rnd.NextDouble() * (VisualizerCanvas.Height - 20) * (_rnd.NextDouble() > 0.7 ? 1.0 : 0.35);
                    rect.Height = newH;
                    Canvas.SetTop(rect, VisualizerCanvas.Height - newH - 8);

                    // color based on height
                    var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(
                        255,
                        (byte)(Math.Min(255, newH * 1.1)),
                        (byte)(Math.Min(200, newH * 0.6)),
                        40));
                    rect.Fill = brush;
                    i++;
                }
            }
        }

        #endregion

        #region ICY Metadata reader (basic)

        private async Task FetchIcyMetadataLoopAsync(string streamUrl, CancellationToken ct)
        {
            // Try repeatedly to fetch metadata every ~7 seconds. Some servers don't support ICY metadata; we gracefully fail.
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var meta = await TryGetIcyMetadataOnceAsync(streamUrl, ct);
                    if (!string.IsNullOrEmpty(meta))
                    {
                        // Update UI
                        Dispatcher.Invoke(() =>
                        {
                            MetadataText.Text = meta;
                            // If metadata contains a URL for artwork, you could set AlbumArt.Source = ...
                            // e.g., if meta contains "StreamTitle='Artist - Title'; StreamUrl='http://...';"
                        });
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { /* ignore single failures */ }

                await Task.Delay(TimeSpan.FromSeconds(7), ct).ContinueWith(t => { }); // swallow Cancelled here
            }
        }

        // This tries to request metadata (Icy-MetaData). Not all streams support it; we attempt once.
        private async Task<string> TryGetIcyMetadataOnceAsync(string streamUrl, CancellationToken ct)
        {
            // Build request with header asking for metadata
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(streamUrl);
            req.Method = "GET";
            req.Headers.Add("Icy-MetaData", "1");
            // Some servers require a user-agent
            req.UserAgent = "CSharpRadioPlayer/1.0";

            using (var resp = (HttpWebResponse)await req.GetResponseAsync())
            {
                // If server didn't send icy-metaint, metadata not supported
                string metaIntHeader = resp.Headers["icy-metaint"];
                if (string.IsNullOrEmpty(metaIntHeader))
                {
                    // Some servers use lowercase or different headers; try reading response headers as well
                    if (!int.TryParse(metaIntHeader, out _))
                    {
                        // no metadata
                        return null;
                    }
                }

                if (!int.TryParse(metaIntHeader, out int metaInt) || metaInt <= 0)
                {
                    return null;
                }

                var stream = resp.GetResponseStream();
                if (stream == null) return null;

                // We need to skip metaInt bytes, then the next byte is metadata length/16
                byte[] buffer = new byte[metaInt];
                int read = 0;
                while (read < metaInt)
                {
                    int r = await stream.ReadAsync(buffer, read, metaInt - read, ct);
                    if (r <= 0) throw new IOException("Unexpected end of stream");
                    read += r;
                }

                int metaLenByte = stream.ReadByte();
                if (metaLenByte < 0) return null;
                int metaLen = metaLenByte * 16;
                if (metaLen == 0) return null;

                byte[] metaBuf = new byte[metaLen];
                read = 0;
                while (read < metaLen)
                {
                    int r = await stream.ReadAsync(metaBuf, read, metaLen - read, ct);
                    if (r <= 0) break;
                    read += r;
                }

                string metaString = Encoding.UTF8.GetString(metaBuf, 0, read).Trim('\0', ' ', '\r', '\n');
                // typical format: StreamTitle='Artist - Title';StreamUrl='...';
                var title = ParseStreamTitle(metaString);
                if (!string.IsNullOrEmpty(title)) return title;
                return metaString;
            }
        }

        private string ParseStreamTitle(string meta)
        {
            if (string.IsNullOrEmpty(meta)) return null;
            try
            {
                // crude parser for StreamTitle='...';
                int i = meta.IndexOf("StreamTitle='", StringComparison.OrdinalIgnoreCase);
                if (i >= 0)
                {
                    i += "StreamTitle='".Length;
                    int j = meta.IndexOf("';", i, StringComparison.Ordinal);
                    if (j > i)
                    {
                        return meta.Substring(i, j - i);
                    }
                }

                // fallback: if meta contains "title=" or simple text, return trimmed
                return meta;
            }
            catch { return null; }
        }

        #endregion

        private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {

        }
    }
}
