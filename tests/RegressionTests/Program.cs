using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OpenCvSharp;
using UnifiedPhotoBooth;

internal static class Program
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "PhotoboothRegression_" + Guid.NewGuid().ToString("N"));
    private static int _passed;

    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(TempDir);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            if (args.Contains("--printer-check"))
            {
                using var server = new System.Printing.LocalPrintServer();
                foreach (string name in new[] { "DS-RX1", "Microsoft XPS Document Writer" })
                {
                    using var queue = server.GetPrintQueue(name);
                    Console.WriteLine($"Printer: {queue.Name}, offline={queue.IsOffline}");

                    foreach (string preset in new[] { "4x6", "PR 4x6", "6x8", "PR 4x6 x 2", "Custom" })
                    foreach (string orientation in new[] { "Портрет", "Альбом", "Авто" })
                    {
                        var settings = new AppSettings { PaperPreset = preset, PrintOrientation = orientation, PrintWidth = 21, PrintHeight = 29.7 };
                        var printer = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoPrinter");
                        var prepared = printer.GetMethod("Prepare").Invoke(null, new object[] { queue, settings, 1800, 1200 });
                        var type = prepared.GetType();
                        double width = (double)type.GetProperty("Width").GetValue(prepared);
                        double height = (double)type.GetProperty("Height").GetValue(prepared);
                        bool rotated = (bool)type.GetProperty("RotateImage").GetValue(prepared);
                        Assert(width > 0 && height > 0, "Driver page has invalid dimensions");
                        Assert(((width > height) != rotated) == (orientation != "Портрет"), "Driver page and photo rotation have the wrong orientation");
                        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96,
                            System.Windows.Media.PixelFormats.Bgr24, null, new byte[] { 30, 90, 150, 30, 90, 150, 30, 90, 150, 30, 90, 150 }, 6);
                        var page = (System.Windows.Documents.FixedPage)printer.GetMethod("CreatePage").Invoke(null, new object[] { bitmap, prepared, settings });
                        string xps = Path.Combine(TempDir, $"{name}-{preset.Replace(' ', '_')}-{orientation}.xps");
                        using (var output = new System.Windows.Xps.Packaging.XpsDocument(xps, FileAccess.Write))
                            System.Windows.Xps.Packaging.XpsDocument.CreateXpsDocumentWriter(output).Write(page, (System.Printing.PrintTicket)type.GetProperty("Ticket").GetValue(prepared));
                        using var read = new System.Windows.Xps.Packaging.XpsDocument(xps, FileAccess.Read);
                        var paginator = read.GetFixedDocumentSequence().DocumentPaginator;
                        paginator.ComputePageCount();
                        Assert(paginator.PageCount == 1, "Adapted print document has more than one page");
                        Console.WriteLine($"  {preset} {orientation}: adapted, page={width:F1}x{height:F1}, rotated={rotated}, XPS=1 page");
                    }
                }
                Console.WriteLine("No print jobs submitted.");
                return 0;
            }
            if (args.Contains("--settings-layout"))
            {
                SettingsWindow.AppSettings = new AppSettings { PrintOrientation = "Альбом", PhotoCount = 1, PhotoProcessingMode = ImageProcessingMode.Crop };
                var owner = new System.Windows.Window();
                app.MainWindow = owner;
                new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
                var window = new SettingsWindow();
                Assert(Field<TextBox>(window, "txtPhotoOutputWidth").Text == "1800" && Field<TextBox>(window, "txtPhotoOutputHeight").Text == "1200", "Settings did not display the actual landscape size");
                var orientation = Field<ComboBox>(window, "cbPhotoOutputOrientation");
                orientation.SelectedValue = "Dimensions";
                Field<TextBox>(window, "txtPhotoOutputWidth").Text = "1920";
                Field<TextBox>(window, "txtPhotoOutputHeight").Text = "1080";
                Call(window, "ApplyPhotoOutputSettings");
                Assert(SettingsWindow.AppSettings.PhotoOutputWidth == 1920 && SettingsWindow.AppSettings.PhotoOutputHeight == 1080 && SettingsWindow.AppSettings.PhotoOutputOrientation == "Dimensions", "Settings controls lost the custom resolution");
                var content = (System.Windows.Controls.Grid)window.Content;
                content.Children.OfType<TabControl>().Single().SelectedIndex = 1;
                content.Measure(new System.Windows.Size(1000, 760));
                content.Arrange(new System.Windows.Rect(0, 0, 1000, 760));
                content.UpdateLayout();
                var screenshot = new System.Windows.Media.Imaging.RenderTargetBitmap(1000, 760, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                screenshot.Render(content);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(screenshot));
                string output = Path.Combine(Directory.GetCurrentDirectory(), "bin", "settings-photo-layout.png");
                using (var file = File.Create(output)) encoder.Save(file);
                window.Close();
                owner.Close();
                Console.WriteLine("PASS settings controls and layout: " + output);
                return 0;
            }
            if (args.Contains("--preview-rates"))
            {
                foreach (int index in new[] { 0, 1 })
                {
                    foreach (int fps in new[] { 0, 30, 60 })
                    {
                        SettingsWindow.AppSettings = new AppSettings { PreviewFps = fps };
                        using var camera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
                        Assert(camera.IsOpened(), $"Camera {index} could not be opened");
                        typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.CameraConfiguration").GetMethod("ConfigurePhoto").Invoke(null, new object[] { camera });
                        using var frame = new Mat();
                        for (int i = 0; i < 5; i++) Assert(camera.Read(frame), "No camera frame");
                        var watch = Stopwatch.StartNew();
                        for (int i = 0; i < 30; i++) Assert(camera.Read(frame) && !frame.Empty(), "No camera frame");
                        Console.WriteLine($"Camera {index}, request={(fps == 0 ? "Auto" : fps.ToString())}: {frame.Width}x{frame.Height}, measured={30 / watch.Elapsed.TotalSeconds:F1} FPS");
                    }
                    SettingsWindow.AppSettings = new AppSettings { PreviewFps = 60, VideoFps = 30 };
                    using var videoCamera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
                    Assert(videoCamera.IsOpened(), $"Video camera {index} could not be opened");
                    typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.CameraConfiguration").GetMethod("ConfigureVideo").Invoke(null, new object[] { videoCamera });
                    using var videoFrame = new Mat();
                    Assert(videoCamera.Read(videoFrame) && !videoFrame.Empty(), "Video preview lost frames when requesting 60 FPS");
                    Console.WriteLine($"Camera {index}, video preview request=60: valid {videoFrame.Width}x{videoFrame.Height} frame");
                }
                return 0;
            }
            if (args.Contains("--camera-fps"))
            {
                foreach (int index in new[] { 0, 1 })
                {
                    foreach (string preset in new[] { "video defaults", "previous photo config", "fixed photo config" })
                    {
                        using var camera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
                        Assert(camera.IsOpened(), $"Camera {index} could not be opened");
                        if (preset == "previous photo config")
                        {
                            camera.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
                            camera.Set(VideoCaptureProperties.FrameWidth, 1920);
                            camera.Set(VideoCaptureProperties.FrameHeight, 1080);
                            camera.Set(VideoCaptureProperties.Fps, 30);
                        }
                        if (preset == "fixed photo config")
                            typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.CameraConfiguration").GetMethod("ConfigurePhoto").Invoke(null, new object[] { camera });
                        using var frame = new Mat();
                        for (int i = 0; i < 5; i++) Assert(camera.Read(frame), "No camera frame");
                        var watch = Stopwatch.StartNew();
                        int count = 0;
                        while (count < 45 && watch.Elapsed.TotalSeconds < 5)
                        {
                            Assert(camera.Read(frame) && !frame.Empty(), "No camera frame");
                            count++;
                        }
                        int code = (int)camera.Get(VideoCaptureProperties.FourCC);
                        string fourcc = new string(Enumerable.Range(0, 4).Select(n => (char)((code >> (8 * n)) & 255)).ToArray());
                        if (fourcc.Any(c => c < 32 || c > 126)) fourcc = $"0x{code:X8}";
                        Console.WriteLine($"Camera {index}, {preset}: {frame.Width}x{frame.Height}, codec={fourcc}, reported={camera.Get(VideoCaptureProperties.Fps):F1}, measured={count / watch.Elapsed.TotalSeconds:F1} FPS");
                    }
                }
                return 0;
            }
            if (args.Contains("--preview-benchmark"))
            {
                using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(30, 90, 150));
                var processor = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoImageProcessor").GetMethod("Resize");
                var buffer = Activator.CreateInstance(typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PreviewFrameBuffer"));
                Action legacy = () =>
                {
                    using var resized = (Mat)processor.Invoke(null, new object[] { frame, 1800, 1200, ImageProcessingMode.Stretch });
                    var bitmap = OpenCvSharp.WpfExtensions.BitmapSourceConverter.ToBitmapSource(resized);
                    bitmap.Freeze();
                };
                Action optimized = () => { Call(buffer, "PublishPhoto", frame, ImageProcessingMode.Stretch); Call(buffer, "TakeLatest"); };
                foreach (var action in new[] { legacy, optimized }) for (int i = 0; i < 10; i++) action();
                foreach (var entry in new[] { (Name: "Previous processing (1800x1200)", Action: legacy), (Name: "Output-aware preview processing", Action: optimized) })
                {
                    var watch = Stopwatch.StartNew();
                    for (int i = 0; i < 100; i++) entry.Action();
                    Console.WriteLine($"{entry.Name}: {watch.Elapsed.TotalMilliseconds / 100:F2} ms/frame");
                }
                return 0;
            }
            if (args.Contains("--cameras"))
            {
                foreach (int index in new[] { 0, 1, 0 })
                {
                    using var camera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
                    Assert(camera.IsOpened(), $"Camera {index} could not be opened");
                    using var image = new Mat();
                    Assert(camera.Read(image) && !image.Empty(), $"Camera {index} did not supply a frame");
                    Console.WriteLine($"PASS Camera {index}: {image.Width}x{image.Height}, {image.Channels()} channels");
                }
                return 0;
            }
            string fixture = CreateVideo();
            Test("Offline startup, event creation and reload use the real local service path", () =>
            {
                string state = Path.Combine(TempDir, "offline-events");
                var service = CreateOfflineDrive(state);
                var defaults = service.ListEvents();
                Assert(!service.IsOnline && defaults.Count > 0, "Offline startup needs the cloud");
                string id = service.CreateEvent("Тест | без сети");
                var restarted = CreateOfflineDrive(state);
                Assert(restarted.ListEvents()["Тест | без сети"] == id && restarted.GetCachedEventName(id) == "Тест | без сети", "Offline event was lost after restart");
            });
            Test("A failed cloud read falls back to the cached events within its deadline", () =>
            {
                var service = CreateOfflineDrive(Path.Combine(TempDir, "lost-connection"));
                string id = service.CreateEvent("Сохранённое событие");
                using var api = new Google.Apis.Drive.v3.DriveService(new Google.Apis.Services.BaseClientService.Initializer
                {
                    ApplicationName = "offline-regression", HttpClientFactory = new OfflineHttpFactory()
                });
                Set(service, "_driveService", api);
                Set(service, "_isOnline", true);
                var watch = Stopwatch.StartNew();
                Assert(service.ListEvents()["Сохранённое событие"] == id && !service.IsOnline, "Lost connection discarded local events");
                Assert(watch.Elapsed.TotalSeconds < 7, "Offline fallback exceeded its deadline");
            });
            Test("Offline photo and video are saved and remain visible in their event gallery", () =>
            {
                SettingsWindow.AppSettings = new AppSettings { PhotoCount = 1, PhotoProcessingMode = ImageProcessingMode.Crop };
                var service = CreateOfflineDrive(Path.Combine(TempDir, "offline-media"));
                string eventId = service.CreateEvent("Локальная съёмка");
                var photo = new PhotoBoothPage(service, eventId);
                var video = new VideoBoothPage(service, eventId);
                string photoPath = null, videoPath = null;
                try
                {
                    Photos(photo).Add(new Mat(360, 640, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                    Call(photo, "ProcessPhotos");
                    photoPath = Field<string>(photo, "_finalImagePath");
                    string audio = Path.Combine(TempDir, "offline-audio.wav");
                    using (var wav = new NAudio.Wave.WaveFileWriter(audio, new NAudio.Wave.WaveFormat(44100, 16, 1)))
                        wav.Write(new byte[88200], 0, 88200);
                    string merged = Path.Combine(TempDir, "offline-video.mp4");
                    Call(video, "MergeVideoAndAudio", fixture, audio, merged);
                    Set(video, "_recordingFilePath", merged);
                    Call(video, "SaveVideoLocally");
                    videoPath = Field<string>(video, "_recordingFilePath");
                    Assert(File.Exists(photoPath) && File.Exists(videoPath), "Offline media was not saved");
                    using var check = new VideoCapture(videoPath);
                    Assert(check.IsOpened() && check.Get(VideoCaptureProperties.FrameCount) > 0, "Offline FFmpeg output is not a readable video");
                    var gallery = new GalleryPage(eventId, service);
                    Call(gallery, "LoadGalleryItems");
                    var cards = Field<System.Windows.Controls.Panel>(gallery, "galleryPanel").Children.OfType<Border>().ToList();
                    Assert(cards.Count == 2, "Selected event hid offline media or mixed it with another event");
                    Assert(!File.Exists(Path.ChangeExtension(photoPath, null) + "_qr.png"), "Offline save generated a misleading cloud QR");
                }
                finally
                {
                    photo.SuspendCamera();
                    foreach (string path in new[] { photoPath, videoPath })
                        if (path != null) { File.Delete(path); File.Delete(path + ".event.json"); }
                }
            });
            Test("Prepared photo pages respect margins and serialize to a one-page XPS file", () =>
            {
                var assembly = typeof(PhotoBoothPage).Assembly;
                var preparedType = assembly.GetType("UnifiedPhotoBooth.PreparedPhotoPrint");
                var printer = assembly.GetType("UnifiedPhotoBooth.PhotoPrinter");
                foreach (var size in new[] { new OpenCvSharp.Size(1200, 1800), new OpenCvSharp.Size(1800, 1200), new OpenCvSharp.Size(1600, 1600) })
                foreach (var mode in new[] { ImageProcessingMode.Crop, ImageProcessingMode.Scale, ImageProcessingMode.Stretch })
                {
                    string jpeg = Path.Combine(TempDir, $"print-{size.Width}-{mode}.jpg");
                    using (var pixels = new Mat(size.Height, size.Width, MatType.CV_8UC3, new Scalar(30, 90, 150))) Cv2.ImWrite(jpeg, pixels);
                    var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                    bitmap.BeginInit(); bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bitmap.UriSource = new Uri(jpeg); bitmap.EndInit();
                    var prepared = Activator.CreateInstance(preparedType);
                    preparedType.GetProperty("Width").SetValue(prepared, 600.0);
                    preparedType.GetProperty("Height").SetValue(prepared, 400.0);
                    preparedType.GetProperty("ImageableArea").SetValue(prepared, new System.Windows.Rect(10, 15, 580, 370));
                    var ticket = new System.Printing.PrintTicket { PageMediaSize = new System.Printing.PageMediaSize(600, 400) };
                    var page = (System.Windows.Documents.FixedPage)printer.GetMethod("CreatePage").Invoke(null, new object[] { bitmap, prepared, new AppSettings { PrintProcessingMode = mode } });
                    Assert(page.ClipToBounds && System.Windows.Documents.FixedPage.GetLeft(page.Children[0]) == 10 && System.Windows.Documents.FixedPage.GetTop(page.Children[0]) == 15, "Printer margins were lost");
                    string xps = Path.ChangeExtension(jpeg, ".xps");
                    using (var output = new System.Windows.Xps.Packaging.XpsDocument(xps, FileAccess.Write))
                        System.Windows.Xps.Packaging.XpsDocument.CreateXpsDocumentWriter(output).Write(page, ticket);
                    using var read = new System.Windows.Xps.Packaging.XpsDocument(xps, FileAccess.Read);
                    var paginator = read.GetFixedDocumentSequence().DocumentPaginator;
                    paginator.ComputePageCount();
                    Assert(paginator.PageCount == 1 && Math.Abs(paginator.GetPage(0).Size.Width - 600) < 1, "Serialized print document has the wrong page count or size");
                    var rendered = new System.Windows.Media.Imaging.RenderTargetBitmap(600, 400, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rendered.Render(paginator.GetPage(0).Visual);
                    var pixel = new byte[4];
                    rendered.CopyPixels(new Int32Rect(300, 200, 1, 1), pixel, 4, 0);
                    Assert(pixel[3] > 0 && pixel.Take(3).Any(channel => channel < 240), "Serialized print page lost the photo");
                }
            });
            Test("A driver with fixed orientation prints the rotated photo across its accepted page", () =>
            {
                var assembly = typeof(PhotoBoothPage).Assembly;
                var preparedType = assembly.GetType("UnifiedPhotoBooth.PreparedPhotoPrint");
                var printer = assembly.GetType("UnifiedPhotoBooth.PhotoPrinter");
                using var source = new Mat(200, 400, MatType.CV_8UC3, new Scalar(20, 40, 180));
                Cv2.Rectangle(source, new OpenCvSharp.Rect(200, 0, 200, 200), new Scalar(180, 40, 20), -1);
                var bitmap = OpenCvSharp.WpfExtensions.BitmapSourceConverter.ToBitmapSource(source);
                foreach (var mode in new[] { ImageProcessingMode.Crop, ImageProcessingMode.Scale, ImageProcessingMode.Stretch })
                foreach (bool borderless in new[] { false, true })
                {
                    var prepared = Activator.CreateInstance(preparedType);
                    preparedType.GetProperty("Width").SetValue(prepared, 200.0);
                    preparedType.GetProperty("Height").SetValue(prepared, 400.0);
                    preparedType.GetProperty("ImageableArea").SetValue(prepared, new System.Windows.Rect(0, 0, 200, 400));
                    preparedType.GetProperty("RotateImage").SetValue(prepared, true);
                    var page = (System.Windows.Documents.FixedPage)printer.GetMethod("CreatePage").Invoke(null,
                        new object[] { bitmap, prepared, new AppSettings { PrintProcessingMode = mode, PrintStretchFull = borderless } });
                    var rendered = new System.Windows.Media.Imaging.RenderTargetBitmap(200, 400, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rendered.Render(page);
                    var top = new byte[4]; var bottom = new byte[4];
                    rendered.CopyPixels(new Int32Rect(100, 100, 1, 1), top, 4, 0);
                    rendered.CopyPixels(new Int32Rect(100, 300, 1, 1), bottom, 4, 0);
                    Assert(top[3] == 255 && bottom[3] == 255 && Math.Abs(top[2] - bottom[2]) > 100,
                        "Photo bands were not rotated into the fixed driver page");
                }
            });
            Test("Manually entered portrait dimensions survive the settings Save and reopen flow", () =>
            {
                var oldSettings = SettingsWindow.AppSettings;
                using var settingsScope = (IDisposable)typeof(SettingsManager).GetMethod("UseSettingsFileForTesting", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { Path.Combine(TempDir, "settings-roundtrip.json") });
                var owner = new System.Windows.Window();
                app.MainWindow = owner;
                new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
                SettingsWindow editing = null;
                PhotoBoothPage page = null;
                string saved = null;
                try
                {
                    SettingsWindow.AppSettings = new AppSettings { PrintOrientation = "Альбом", PhotoCount = 1, PhotoProcessingMode = ImageProcessingMode.Crop };
                    Assert(SettingsManager.SaveSettings(SettingsWindow.AppSettings), "Cannot create isolated settings file");
                    editing = new SettingsWindow();
                    Assert(Field<TextBox>(editing, "txtPhotoOutputWidth").Text == "1800", "Test must start from landscape");
                    Field<TextBox>(editing, "txtPhotoOutputWidth").Text = "1200";
                    Field<TextBox>(editing, "txtPhotoOutputHeight").Text = "1800";
                    Assert(Field<ComboBox>(editing, "cbPhotoOutputOrientation").SelectedValue?.ToString() == "Dimensions", "Manual dimensions still follow the landscape printer");
                    editing.Opacity = 0;
                    editing.ShowInTaskbar = false;
                    editing.ShowActivated = false;
                    editing.Left = editing.Top = -10000;
                    var saving = editing;
                    editing.Dispatcher.BeginInvoke(new Action(() => Call(saving, "BtnSave_Click", null, new RoutedEventArgs())), DispatcherPriority.ApplicationIdle);
                    Assert(editing.ShowDialog() == true, "Settings Save did not report success to the main window");
                    editing = null;
                    SettingsWindow.AppSettings = SettingsManager.LoadSettings();
                    Assert(SettingsWindow.AppSettings.PhotoOutputWidth == 1200 && SettingsWindow.AppSettings.PhotoOutputHeight == 1800 && SettingsWindow.AppSettings.PrintOrientation == "Альбом", "Saved dimensions were swapped by printer orientation");
                    editing = new SettingsWindow();
                    Assert(Field<TextBox>(editing, "txtPhotoOutputWidth").Text == "1200" && Field<TextBox>(editing, "txtPhotoOutputHeight").Text == "1800", "Reopening settings lost portrait dimensions");
                    Field<TextBox>(editing, "txtPhotoOutputWidth").Text = "1800";
                    Field<TextBox>(editing, "txtPhotoOutputHeight").Text = "1200";
                    Call(editing, "ApplyPhotoOutputSettings");
                    editing.Close();
                    editing = null;
                    Assert(SettingsWindow.AppSettings.PhotoOutputWidth == 1200 && SettingsManager.LoadSettings().PhotoOutputWidth == 1200, "Cancel leaked draft changes into memory or disk");
                    var persisted = SettingsManager.LoadSettings();
                    page = PhotoPage(fixture);
                    SettingsWindow.AppSettings = persisted;
                    Photos(page).Add(new Mat(360, 640, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                    Call(page, "ProcessPhotos");
                    saved = Field<string>(page, "_finalImagePath");
                    using var jpeg = Cv2.ImRead(saved);
                    Assert(jpeg.Width == 1200 && jpeg.Height == 1800, "Actual saved JPEG did not use reopened settings");
                }
                finally
                {
                    editing?.Close();
                    if (saved != null) File.Delete(saved);
                    page?.SuspendCamera();
                    owner.Close();
                    SettingsWindow.AppSettings = oldSettings;
                }
            });
            Test("Changing output settings rebuilds the currently displayed result from retained originals", () =>
            {
                var page = PhotoPage(fixture);
                SettingsWindow.AppSettings.PhotoCount = 1;
                SettingsWindow.AppSettings.PrintOrientation = "Альбом";
                Photos(page).Add(new Mat(360, 640, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                string first = null, second = null;
                try
                {
                    Call(page, "ProcessPhotos");
                    first = Field<string>(page, "_finalImagePath");
                    page.SuspendForSettingsAsync().GetAwaiter().GetResult();
                    Assert(Photos(page).Count == 1, "Opening settings discarded the originals needed for a new crop");
                    SettingsWindow.AppSettings.PhotoOutputOrientation = "Dimensions";
                    SettingsWindow.AppSettings.PhotoOutputWidth = 1200;
                    SettingsWindow.AppSettings.PhotoOutputHeight = 1800;
                    Call(page, "ApplySavedPhotoSettings");
                    second = Field<string>(page, "_finalImagePath");
                    var displayed = (System.Windows.Media.Imaging.BitmapSource)Field<System.Windows.Controls.Image>(page, "imgResult").Source;
                    Assert(displayed.PixelWidth == 1200 && displayed.PixelHeight == 1800 && first != second && File.Exists(first), "Displayed result stayed stale or overwrote the original file");
                    using var jpeg = Cv2.ImRead(second);
                    Assert(jpeg.Width == 1200 && jpeg.Height == 1800, "Rebuilt JPEG stayed landscape");
                    Call(page, "ApplySavedPhotoSettings");
                    Assert(Field<string>(page, "_finalImagePath") == second, "Unchanged settings created another result");
                }
                finally
                {
                    if (first != null) File.Delete(first);
                    if (second != null) File.Delete(second);
                    page.SuspendCamera();
                }
            });
            Test("Landscape printing produces a landscape saved photo with older settings", () =>
            {
                var page = PhotoPage(fixture);
                SettingsWindow.AppSettings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"PhotoCount\":1,\"PrintOrientation\":\"Альбом\"}");
                Photos(page).Add(new Mat(480, 320, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                string saved = null;
                try
                {
                    Call(page, "ProcessPhotos");
                    saved = Field<string>(page, "_finalImagePath");
                    using var image = Cv2.ImRead(saved);
                    Assert(image.Width == 1800 && image.Height == 1200, "Landscape remained a hard-coded portrait");
                }
                finally { if (saved != null) File.Delete(saved); page.SuspendCamera(); }
            });
            Test("Custom output sizes and portrait orientation are independent of printer orientation", () =>
            {
                var layout = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoLayout");
                var settings = new AppSettings { PhotoOutputWidth = 1920, PhotoOutputHeight = 1080, PhotoOutputOrientation = "Dimensions", PrintOrientation = "Портрет" };
                var custom = (OpenCvSharp.Size)layout.GetMethod("OutputSize").Invoke(null, new object[] { settings });
                Assert(custom.Width == 1920 && custom.Height == 1080, "Custom dimensions were overridden by the printer");
                settings.PhotoOutputOrientation = "Portrait";
                var portrait = (OpenCvSharp.Size)layout.GetMethod("OutputSize").Invoke(null, new object[] { settings });
                Assert(portrait.Width == 1080 && portrait.Height == 1920, "Portrait dimensions were not swapped");
                settings.PhotoOutputOrientation = "Dimensions";
                settings.PhotoOutputWidth = settings.PhotoOutputHeight = 1600;
                var square = (OpenCvSharp.Size)layout.GetMethod("OutputSize").Invoke(null, new object[] { settings });
                Assert(square.Width == 1600 && square.Height == 1600, "Square output was forced into a photo-paper ratio");
                var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(settings));
                var persisted = (OpenCvSharp.Size)layout.GetMethod("OutputSize").Invoke(null, new object[] { restored });
                Assert(persisted == square, "Custom output geometry did not survive settings persistence");
            });
            Test("Preview crop matches saved content for horizontal and vertical camera frames", () =>
            {
                var processor = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoImageProcessor");
                var layout = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoLayout");
                foreach (var sourceSize in new[] { new OpenCvSharp.Size(480, 320), new OpenCvSharp.Size(320, 480) })
                foreach (string orientation in new[] { "Portrait", "Landscape", "Dimensions" })
                {
                    var page = PhotoPage(fixture);
                    var settings = SettingsWindow.AppSettings;
                    settings.PhotoCount = 1;
                    settings.PhotoOutputOrientation = orientation;
                    if (orientation == "Dimensions") settings.PhotoOutputWidth = settings.PhotoOutputHeight = 1600;
                    settings.PhotoProcessingMode = ImageProcessingMode.Crop;
                    settings.TextElements.Add(new UnifiedPhotoBooth.TextElement { Enabled = false });
                    using var source = new Mat(sourceSize.Height, sourceSize.Width, MatType.CV_8UC3);
                    for (int y = 0; y < source.Height; y++)
                        for (int x = 0; x < source.Width; x++) source.Set(y, x, new Vec3b((byte)(x * 255 / source.Width), (byte)(y * 255 / source.Height), 128));
                    Photos(page).Add(source.Clone());
                    var areas = (IReadOnlyList<OpenCvSharp.Rect>)layout.GetMethod("PhotoAreas").Invoke(null, new object[] { settings, 1 });
                    using var preview = (Mat)processor.GetMethod("Preview").Invoke(null, new object[] { source, areas[0], ImageProcessingMode.Crop });
                    using var collage = (Mat)Call(page, "CreateCollage");
                    using var content = new Mat(collage, areas[0]);
                    using var reduced = new Mat();
                    Cv2.Resize(content, reduced, preview.Size());
                    Assert(Cv2.Norm(preview, reduced, NormTypes.INF) <= 2, "Preview and saved photo have different crops");
                    page.SuspendCamera();
                }
            });
            Test("Collage slots stay within the output and preview uses the current slot ratio", () =>
            {
                var layout = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoLayout");
                foreach (string orientation in new[] { "Portrait", "Landscape" })
                for (int count = 1; count <= 4; count++)
                {
                    var settings = new AppSettings { PhotoCount = count, PhotoOutputOrientation = orientation };
                    var size = (OpenCvSharp.Size)layout.GetMethod("OutputSize").Invoke(null, new object[] { settings });
                    var areas = (IReadOnlyList<OpenCvSharp.Rect>)layout.GetMethod("PhotoAreas").Invoke(null, new object[] { settings, count });
                    Assert(areas.Count == count && areas.All(a => a.X >= 0 && a.Y >= 0 && a.Right <= size.Width && a.Bottom <= size.Height), "Collage slot is out of bounds");
                    if (count == 3) Assert(areas[0].Width * areas[2].Height != areas[2].Width * areas[0].Height, "Test needs different slot ratios");
                }
            });
            Test("Template coordinates scale once when output orientation changes", () =>
            {
                string path = Path.Combine(TempDir, "frame.png");
                using var template = new Mat(180, 120, MatType.CV_8UC3, Scalar.White);
                Cv2.ImWrite(path, template);
                var settings = new AppSettings { PhotoCount = 1, PhotoOutputOrientation = "Landscape", FrameTemplatePath = path };
                settings.PhotoPositions.Add(new PhotoPosition { X = 100, Y = 200, Width = 400, Height = 600 });
                var layout = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoLayout");
                var before = ((IReadOnlyList<OpenCvSharp.Rect>)layout.GetMethod("PhotoAreas").Invoke(null, new object[] { settings, 1 }))[0];
                layout.GetMethod("AdaptEditorCoordinates").Invoke(null, new object[] { settings });
                var after = ((IReadOnlyList<OpenCvSharp.Rect>)layout.GetMethod("PhotoAreas").Invoke(null, new object[] { settings, 1 }))[0];
                layout.GetMethod("AdaptEditorCoordinates").Invoke(null, new object[] { settings });
                var again = ((IReadOnlyList<OpenCvSharp.Rect>)layout.GetMethod("PhotoAreas").Invoke(null, new object[] { settings, 1 }))[0];
                Assert(before == after && after == again && settings.PhotoLayoutWidth == 1800 && settings.PhotoLayoutHeight == 1200, "Template was scaled twice");
            });
            Test("Print orientation is applied once and centimetres are converted correctly", () =>
            {
                var printing = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoPrintSettings");
                var settings = new AppSettings { PrintOrientation = "Альбом", PaperPreset = "Custom" };
                var ticket = new System.Printing.PrintTicket();
                printing.GetMethod("Apply").Invoke(null, new object[] { ticket, settings, 1200, 1800 });
                Assert(ticket.PageOrientation == System.Printing.PageOrientation.Landscape, "Explicit landscape was ignored");
                Assert(Math.Abs(ticket.PageMediaSize.Width.Value - 384) < 0.01 && Math.Abs(ticket.PageMediaSize.Height.Value - 576) < 0.01, "Paper was rotated twice or centimetres were treated as inches");
                settings.PaperPreset = "PR 4x6";
                printing.GetMethod("Apply").Invoke(null, new object[] { ticket, settings, 1200, 1800 });
                Assert(ticket.PageOrientation == System.Printing.PageOrientation.Landscape, "PR paper silently forced portrait");
                settings.PaperPreset = "PR 3.5x5";
                printing.GetMethod("Apply").Invoke(null, new object[] { ticket, settings, 1200, 1800 });
                Assert(ticket.PageMediaSize.Width == 336 && ticket.PageMediaSize.Height == 480, "Legacy PR paper size was lost");
            });
            Test("Photo camera negotiation preserves MJPEG after changing size and FPS", () =>
            {
                var mode = new Dictionary<VideoCaptureProperties, double>();
                int rawFormat = VideoWriter.FourCC('Y', 'U', 'Y', '2');
                Func<VideoCaptureProperties, double, bool> set = (property, value) =>
                {
                    // Model DirectShow rebuilding the stream without the earlier FourCC.
                    if (property != VideoCaptureProperties.FourCC) mode[VideoCaptureProperties.FourCC] = rawFormat;
                    mode[property] = value;
                    return true;
                };
                var configuration = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.CameraConfiguration");
                configuration.GetMethod("ConfigurePhotoProperties", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { set, 30 });
                Assert(mode[VideoCaptureProperties.FrameWidth] == 1920 && mode[VideoCaptureProperties.FrameHeight] == 1080,
                    "Full HD photo resolution changed");
                Assert(mode[VideoCaptureProperties.Fps] == 30, "Preview did not request 30 FPS");
                Assert(mode[VideoCaptureProperties.FourCC] == VideoWriter.FourCC('M', 'J', 'P', 'G'),
                    "Stream negotiation reverted to the slow raw format");
            });
            Test("Auto preview leaves native FPS untouched and 60 FPS is requested before MJPEG", () =>
            {
                var configuration = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.CameraConfiguration");
                var configure = configuration.GetMethod("ConfigurePhotoProperties", BindingFlags.NonPublic | BindingFlags.Static);
                var calls = new List<(VideoCaptureProperties Property, double Value)>();
                Func<VideoCaptureProperties, double, bool> set = (property, value) => { calls.Add((property, value)); return true; };
                configure.Invoke(null, new object[] { set, 0 });
                Assert(!calls.Any(c => c.Property == VideoCaptureProperties.Fps), "Auto forced the driver's frame rate");
                calls.Clear();
                configure.Invoke(null, new object[] { set, 60 });
                Assert(calls.Any(c => c.Property == VideoCaptureProperties.Fps && c.Value == 60), "60 FPS was not requested");
                Assert(calls[^1].Property == VideoCaptureProperties.FourCC, "FPS selection broke MJPEG negotiation");
            });
            Test("Preview rate controls both screens and does not lower the recording rate", () =>
            {
                SettingsWindow.AppSettings = new AppSettings { PreviewFps = 60, VideoFps = 30 };
                var photo = new PhotoBoothPage(OfflineDrive());
                var video = new VideoBoothPage(OfflineDrive());
                Assert(Math.Abs(Field<DispatcherTimer>(photo, "_previewTimer").Interval.TotalMilliseconds - 1000.0 / 60) < 0.1, "Photo preview still capped at 30 FPS");
                Assert(Math.Abs(Field<DispatcherTimer>(video, "_previewTimer").Interval.TotalMilliseconds - 1000.0 / 60) < 0.1, "Video preview still capped at 30 FPS");
                var rates = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PreviewFrameRate");
                var captureInterval = (TimeSpan)rates.GetMethod("CaptureInterval").Invoke(null, new object[] { 15, 60.0 });
                Assert(Math.Abs(captureInterval.TotalMilliseconds - 1000.0 / 60) < 0.1, "15 FPS preview lowered 60 FPS capture");
                Assert(SettingsWindow.AppSettings.VideoFps == 30, "Preview setting changed the recording setting");
            });
            Test("Preview FPS survives serialization and older settings keep 30 FPS", () =>
            {
                foreach (int fps in new[] { 0, 15, 24, 25, 30, 50, 60 })
                {
                    string json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { PreviewFps = fps });
                    var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json);
                    typeof(SettingsManager).GetMethod("ValidateSettings", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { restored });
                    Assert(restored.PreviewFps == fps, $"Preview FPS {fps} did not survive persistence");
                }
                var older = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"CameraIndex\":1}");
                Assert(older.PreviewFps == 30, "Older configuration changed its default frame rate");
                var invalid = new AppSettings { PreviewFps = -1 };
                typeof(SettingsManager).GetMethod("ValidateSettings", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { invalid });
                Assert(invalid.PreviewFps == 30, "Invalid preview FPS was not repaired");
            });
            Test("Reset during photo countdown", () =>
            {
                var page = PhotoPage(fixture);
                Call(page, "BtnStart_Click", null, null);
                Call(page, "BtnReset_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Pump(1100);
                Assert(Photos(page).Count == 0, "Reset allowed a photo to be captured");
                Assert(!Field<DispatcherTimer>(page, "_countdownTimer").IsEnabled, "Countdown still active");
                Assert(Field<TextBlock>(page, "txtCountdown").Visibility == Visibility.Collapsed, "Countdown visible after reset");
                page.SuspendCamera();
            });
            Test("Reset between photos cancels deferred capture", () =>
            {
                var page = PhotoPage(fixture);
                Call(page, "BtnStart_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Assert(Photos(page).Count == 1, "Fixture did not capture the first photo");
                Call(page, "BtnReset_Click", null, null);
                Pump(1200);
                Assert(Photos(page).Count == 0, "Cancelled session changed photos");
                Assert(!Field<DispatcherTimer>(page, "_countdownTimer").IsEnabled, "Old delay restarted countdown");
                page.SuspendCamera();
            });
            Test("Old session cannot restart after a new start", () =>
            {
                var page = PhotoPage(fixture);
                Call(page, "BtnStart_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Call(page, "BtnReset_Click", null, null);
                SettingsWindow.AppSettings.PhotoCountdownTime = 10;
                Call(page, "BtnStart_Click", null, null);
                Pump(1200);
                Assert(Photos(page).Count == 0, "Old session captured into the new session");
                Assert(Field<TextBlock>(page, "txtCountdown").Text == "9", "Old continuation replaced the new countdown");
                page.SuspendCamera();
            });
            Test("Unload cancels pending collage processing", () =>
            {
                var page = PhotoPage(fixture);
                SettingsWindow.AppSettings.PhotoCount = 1;
                Call(page, "BtnStart_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Call(page, "PhotoBoothPage_Unloaded", null, null);
                Pump(1200);
                Assert(Field<string>(page, "_finalImagePath") == null, "Unloaded page saved a collage");
                Assert(Field<VideoCapture>(page, "_capture") == null, "Camera was not released");
            });
            Test("Successful photo session saves a valid collage", () =>
            {
                var page = PhotoPage(fixture);
                SettingsWindow.AppSettings.PhotoCount = 1;
                Call(page, "BtnStart_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Pump(1200);
                string saved = Field<string>(page, "_finalImagePath");
                try
                {
                    Assert(File.Exists(saved), "Collage was not saved");
                    using var image = Cv2.ImRead(saved);
                    Assert(image.Width == 1200 && image.Height == 1800, "Invalid collage dimensions");
                    page.SuspendCamera();
                    Assert(Field<string>(page, "_finalImagePath") == saved, "Opening settings discarded the completed collage");
                    Call(page, "BtnReset_Click", null, null);
                    Assert(File.Exists(saved), "Reset deleted the finished photo");
                    Assert(Field<string>(page, "_finalImagePath") == null, "Reset retained the previous photo path");
                }
                finally { if (saved != null) File.Delete(saved); page.SuspendCamera(); }
            });
            Test("Video reset cancels countdown and preserves completed recording", () =>
            {
                var page = new VideoBoothPage(OfflineDrive());
                string recording = Path.Combine(TempDir, "keep.avi");
                File.Copy(fixture, recording);
                Set(page, "_recordingFilePath", recording);
                bool started = false;
                Call(Field<object>(page, "_session"), "Start");
                Call(page, "StartCountdown", 1, (Action)(() => started = true));
                Call(page, "BtnReset_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                Pump(1100);
                Assert(!started, "Cancelled video countdown started recording");
                Assert(File.Exists(recording), "Reset deleted a recording");
            });
            Test("All supported collage layouts produce valid images", () =>
            {
                for (int count = 1; count <= 4; count++)
                {
                    var page = PhotoPage(fixture);
                    for (int i = 0; i < count; i++) Photos(page).Add(new Mat(120, 160, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                    using var collage = (Mat)Call(page, "CreateCollage");
                    Assert(collage.Width == 1200 && collage.Height == 1800, $"Invalid layout for {count} photos");
                    page.SuspendCamera();
                }
            });
            Test("Photo processing modes preserve expected geometry", () =>
            {
                using var source = new Mat(100, 200, MatType.CV_8UC3, Scalar.White);
                var processor = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PhotoImageProcessor");
                using var fit = (Mat)processor.GetMethod("Resize").Invoke(null, new object[] { source, 100, 100, ImageProcessingMode.Scale });
                using var crop = (Mat)processor.GetMethod("Resize").Invoke(null, new object[] { source, 100, 100, ImageProcessingMode.Crop });
                Assert(fit.At<Vec3b>(0, 50).Item0 == 0 && fit.At<Vec3b>(50, 50).Item0 == 255, "Scale did not letterbox");
                Assert(crop.At<Vec3b>(0, 50).Item0 == 255, "Crop added unexpected borders");
                Assert(!source.IsDisposed && source.Width == 200, "Processor damaged source ownership");
            });
            Test("Preview keeps only the latest frozen frame and bounds its size", () =>
            {
                var buffer = Activator.CreateInstance(typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.PreviewFrameBuffer"));
                using var source = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
                Call(buffer, "Publish", source);
                source.SetTo(Scalar.White);
                Call(buffer, "Publish", source);
                var bitmap = (System.Windows.Media.Imaging.BitmapSource)Call(buffer, "TakeLatest");
                Assert(bitmap.IsFrozen && bitmap.PixelWidth == 960 && bitmap.PixelHeight == 540, "Preview dimensions or thread safety are wrong");
                byte[] pixel = new byte[3];
                bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 3, 0);
                Assert(pixel[0] == 255, "Preview returned a stale frame");
                Assert(Call(buffer, "TakeLatest") == null, "Preview accumulated old frames");
            });
            Test("Photo UI tick does not read the camera or shrink captured photos", () =>
            {
                var page = PhotoPage(fixture);
                var camera = Field<VideoCapture>(page, "_capture");
                double position = camera.Get(VideoCaptureProperties.PosFrames);
                using var original = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.White);
                Field<Mat>(page, "_latestFrame").Dispose();
                Set(page, "_latestFrame", original.Clone());
                Call(Field<object>(page, "_previewFrames"), "PublishPhoto", original, ImageProcessingMode.Stretch);
                Call(page, "PreviewTimer_Tick", null, EventArgs.Empty);
                Assert(camera.Get(VideoCaptureProperties.PosFrames) == position, "UI thread read the camera");
                Call(page, "BtnStart_Click", null, null);
                Call(page, "CountdownTimer_Tick", null, EventArgs.Empty);
                var captured = (Mat)Photos(page)[0];
                Assert(captured.Width == 1920 && captured.Height == 1080, "Screen optimization reduced photo resolution");
                page.SuspendCamera();
            });
            Test("Photo worker stops before the camera and its frame buffer are released", () =>
            {
                var page = PhotoPage(fixture);
                var camera = Field<VideoCapture>(page, "_capture");
                var cancellation = new System.Threading.CancellationTokenSource();
                Set(page, "_captureCts", cancellation);
                var worker = Task.Run(() => Call(page, "CaptureLoop", camera, cancellation.Token));
                Set(page, "_captureTask", worker);
                Pump(100);
                var stopping = page.SuspendCameraAsync();
                var watch = Stopwatch.StartNew();
                while (!stopping.IsCompleted && watch.Elapsed.TotalSeconds < 3) Pump(10);
                Assert(stopping.IsCompletedSuccessfully && worker.IsCompleted, "Capture worker did not finish");
                Assert(camera.IsDisposed && Field<Mat>(page, "_latestFrame") == null, "Native resources survived camera shutdown");
                Assert(Call(Field<object>(page, "_previewFrames"), "TakeLatest") == null, "Stopped camera left a stale preview");
            });
            Test("Video capture supplies frames and timer writes the expected frame count", () =>
            {
                var page = new VideoBoothPage(OfflineDrive());
                SettingsWindow.AppSettings = new AppSettings();
                using var camera = new VideoCapture(fixture);
                using var cancellation = new System.Threading.CancellationTokenSource();
                var capture = Task.Run(() => Call(page, "CaptureLoop", camera, cancellation.Token));
                System.Threading.Thread.Sleep(250);
                cancellation.Cancel();
                Assert(capture.Wait(3000), "Capture loop did not stop");
                Assert(Field<Mat>(page, "_lastFrame") != null, "Capture did not supply a recording frame");
                string recording = Path.Combine(TempDir, "timed.avi");
                Set(page, "_videoWriter", new VideoWriter(recording, VideoWriter.FourCC('M', 'J', 'P', 'G'), 30, new OpenCvSharp.Size(160, 120)));
                Set(page, "_isRecording", true);
                for (int i = 0; i < 30; i++) Call(page, "RecordingFrameTimer_Tick", new object[] { null });
                Call(page, "CleanupRecording");
                using var result = new VideoCapture(recording);
                Assert(result.Get(VideoCaptureProperties.FrameCount) == 30, "Recording contains missing or duplicate frames");
            });
            Test("Low recording FPS does not throttle live preview", () =>
            {
                SettingsWindow.AppSettings = new AppSettings { VideoFps = 1 };
                var page = new VideoBoothPage(OfflineDrive());
                using var camera = new VideoCapture(fixture);
                using var cancellation = new System.Threading.CancellationTokenSource();
                var capture = Task.Run(() => Call(page, "CaptureLoop", camera, cancellation.Token));
                System.Threading.Thread.Sleep(350);
                cancellation.Cancel();
                Assert(capture.Wait(3000), "Capture did not stop");
                Assert(camera.Get(VideoCaptureProperties.PosFrames) >= 5, "Preview is throttled by recording FPS");
                Call(page, "CleanupRecording");
            });
            Test("Video overlay is reused across frames", () =>
            {
                string overlayPath = Path.Combine(TempDir, "overlay.png");
                using var overlay = new Mat(20, 20, MatType.CV_8UC4, new Scalar(0, 0, 255, 255));
                Cv2.ImWrite(overlayPath, overlay);
                SettingsWindow.AppSettings = new AppSettings { OverlayImagePath = overlayPath };
                var page = new VideoBoothPage(OfflineDrive());
                using var frame = new Mat(120, 160, MatType.CV_8UC3, Scalar.Black);
                Call(page, "ApplyOverlay", frame);
                var cached = Field<Mat>(page, "_cachedOverlay");
                File.Delete(overlayPath);
                frame.SetTo(Scalar.Black);
                Call(page, "ApplyOverlay", frame);
                Assert(ReferenceEquals(cached, Field<Mat>(page, "_cachedOverlay")), "Overlay was reloaded");
                Assert(frame.At<Vec3b>(0, 0).Item2 == 255, "Cached overlay was not applied");
                cached.Dispose();
                SettingsWindow.AppSettings.OverlayImagePath = null;
            });
            Test("Failed upload is reported instead of producing a success QR", () =>
            {
                bool rejected = false;
                try { OfflineDrive().UploadPhotoAsync(fixture, "test", null).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "Offline upload was falsely reported as successful");
            });
            Test("Photo sharing survives a failed upload, event changes and a recovered connection", () =>
            {
                SettingsWindow.AppSettings = new AppSettings { PhotoCount = 1 };
                var service = CreateOfflineDrive(Path.Combine(TempDir, "photo-reconnect"));
                using var handler = new StubDriveHandler { Fail = true };
                using var api = new Google.Apis.Drive.v3.DriveService(new Google.Apis.Services.BaseClientService.Initializer
                    { HttpClientFactory = new StubDriveHttpFactory(handler) });
                Set(service, "_driveService", api);
                Set(service, "_isOnline", true);
                var pages = new List<PhotoBoothPage>();
                var paths = new List<string>();
                try
                {
                    foreach (string eventId in new[] { "local_regression", "cloud-test-10" })
                    {
                        var page = new PhotoBoothPage(service, eventId);
                        pages.Add(page);
                        Photos(page).Add(new Mat(200, 300, MatType.CV_8UC3, new Scalar(30, 90, 150)));
                        Call(page, "RenderPhotos", false);
                        string path = Field<string>(page, "_finalImagePath");
                        paths.Add(path);
                        var share = Field<Button>(page, "btnShare");
                        Assert(share.Visibility == Visibility.Visible && share.IsEnabled, "Event change hid sharing after an error");
                        Complete((Task)Call(page, "ShareMediaAsync", path, true));
                        Assert(!service.IsOnline && share.Visibility == Visibility.Visible && share.IsEnabled, "Failed auto-upload hid or disabled sharing");
                        Assert(!File.Exists(Path.ChangeExtension(path, null) + "_qr.png"), "Failed upload created a success QR");
                    }
                    handler.Fail = false;
                    var last = pages.Last();
                    Complete((Task)Call(last, "ShareMediaAsync", paths.Last(), false));
                    Assert(service.IsOnline && Field<Image>(last, "imgQrCode").Visibility == Visibility.Visible, "Manual retry did not recover without restarting");
                    int calls = handler.Calls;
                    Complete((Task)Call(last, "ShareMediaAsync", paths.Last(), false));
                    Assert(handler.Calls == calls, "Viewing an existing QR uploaded the same photo again");
                    Call(last, "BtnReset_Click", null, null);
                    Assert(Field<Button>(last, "btnShare").Visibility == Visibility.Collapsed, "Reset left sharing visible without a result");
                }
                finally
                {
                    foreach (var page in pages) page.SuspendCamera();
                    foreach (string path in paths) { File.Delete(path); File.Delete(path + ".event.json"); File.Delete(Path.ChangeExtension(path, null) + "_qr.png"); }
                }
            });
            Test("Video sharing retries after a cloud failure and reuses its saved QR", () =>
            {
                SettingsWindow.AppSettings = new AppSettings();
                var service = CreateOfflineDrive(Path.Combine(TempDir, "video-reconnect"));
                using var handler = new StubDriveHandler { Fail = true };
                using var api = new Google.Apis.Drive.v3.DriveService(new Google.Apis.Services.BaseClientService.Initializer
                    { HttpClientFactory = new StubDriveHttpFactory(handler) });
                Set(service, "_driveService", api);
                var page = new VideoBoothPage(service, "cloud-test-10");
                Set(page, "_recordingFilePath", fixture);
                Call(page, "UpdateShareButtonVisibility");
                var share = Field<Button>(page, "btnShare");
                Assert(share.Visibility == Visibility.Visible && share.IsEnabled, "Offline video hid sharing");
                Complete((Task)Call(page, "ShareMediaAsync", fixture, false));
                Assert(!service.IsOnline && share.Visibility == Visibility.Visible && share.IsEnabled, "Video upload failure made sharing disappear");
                handler.Fail = false;
                Complete((Task)Call(page, "ShareMediaAsync", fixture, false));
                Assert(service.IsOnline && Field<Image>(page, "imgQrCode").Visibility == Visibility.Visible, "Video retry did not restore sharing");
                int calls = handler.Calls;
                Complete((Task)Call(page, "ShareMediaAsync", fixture, false));
                Assert(handler.Calls == calls, "Viewing an existing video QR uploaded it again");
                File.Delete(Path.ChangeExtension(fixture, null) + "_qr.png");
            });
            Test("Invalid saved device and capture settings are normalized", () =>
            {
                var settings = new AppSettings { CameraIndex = -1, PhotoCount = 100, VideoFps = double.NaN, TextElements = null,
                    PhotoOutputWidth = int.MaxValue, PhotoLayoutWidth = 0, PhotoOutputOrientation = "unknown" };
                typeof(SettingsManager).GetMethod("ValidateSettings", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { settings });
                Assert(settings.CameraIndex == 0 && settings.PhotoCount == 4 && settings.VideoFps == 30 && settings.TextElements != null, "Invalid settings survived validation");
                Assert(settings.PhotoOutputWidth == 1200 && settings.PhotoOutputHeight == 1800 && settings.PhotoLayoutWidth == 1200 && settings.PhotoOutputOrientation == "Print", "Invalid output geometry survived validation");
            });
            Test("External process timeout remains effective with redirected stderr", () =>
            {
                using var process = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 10")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
                });
                var helper = typeof(PhotoBoothPage).Assembly.GetType("UnifiedPhotoBooth.ExternalProcess");
                var watch = Stopwatch.StartNew();
                bool timedOut = false;
                try { helper.GetMethod("Wait").Invoke(null, new object[] { process, 100 }); }
                catch (TargetInvocationException ex) when (ex.InnerException is TimeoutException) { timedOut = true; }
                Assert(timedOut && process.HasExited && watch.Elapsed.TotalSeconds < 5, "Timeout failed to terminate the process");
            });
            Console.WriteLine($"PASS: {_passed} regression checks");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(TempDir, true); app.Shutdown(); }
    }

    private static PhotoBoothPage PhotoPage(string fixture)
    {
        SettingsWindow.AppSettings = new AppSettings { PhotoCountdownTime = 1, PhotoCount = 2 };
        var page = new PhotoBoothPage(OfflineDrive());
        var camera = new VideoCapture(fixture);
        Set(page, "_capture", camera);
        using var frame = new Mat();
        Assert(camera.Read(frame), "Fixture did not supply a frame");
        Set(page, "_latestFrame", frame.Clone());
        Set(page, "_latestFrameTime", Stopwatch.GetTimestamp());
        Set(page, "_previewRunning", true);
        return page;
    }
    private static GoogleDriveService OfflineDrive() => CreateOfflineDrive(Path.Combine(TempDir, "offline-service"));
    private static GoogleDriveService CreateOfflineDrive(string directory) =>
        (GoogleDriveService)typeof(GoogleDriveService).GetConstructor(PrivateInstance, null, new[] { typeof(Func<bool>), typeof(string) }, null)
            .Invoke(new object[] { (Func<bool>)(() => false), directory });

    private sealed class OfflineHttpFactory : Google.Apis.Http.IHttpClientFactory
    {
        public Google.Apis.Http.ConfigurableHttpClient CreateHttpClient(Google.Apis.Http.CreateHttpClientArgs args) =>
            new Google.Apis.Http.ConfigurableHttpClient(new Google.Apis.Http.ConfigurableMessageHandler(new NoNetworkHandler()));
    }

    private sealed class NoNetworkHandler : System.Net.Http.HttpMessageHandler
    {
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken token)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new System.Net.Http.HttpRequestException("Simulated disconnected network");
        }
    }
    private sealed class StubDriveHttpFactory(StubDriveHandler handler) : Google.Apis.Http.IHttpClientFactory
    {
        public Google.Apis.Http.ConfigurableHttpClient CreateHttpClient(Google.Apis.Http.CreateHttpClientArgs args) =>
            new Google.Apis.Http.ConfigurableHttpClient(new Google.Apis.Http.ConfigurableMessageHandler(handler));
    }
    private sealed class StubDriveHandler : System.Net.Http.HttpMessageHandler
    {
        public bool Fail;
        public int Calls;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken token)
        {
            System.Threading.Interlocked.Increment(ref Calls);
            var response = new System.Net.Http.HttpResponseMessage(Fail ? System.Net.HttpStatusCode.Forbidden : System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new System.Net.Http.StringContent(Fail
                    ? "{\"error\":{\"code\":403,\"message\":\"Simulated cloud denial\"}}"
                    : "{\"id\":\"regression-file\",\"webContentLink\":\"https://example.invalid/photo\"}", System.Text.Encoding.UTF8, "application/json")
            };
            if (request.RequestUri.Query.Contains("uploadType=resumable"))
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=regression");
            return Task.FromResult(response);
        }
    }
    private static void Complete(Task task)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed.TotalSeconds < 10) Pump(10);
        Assert(task.IsCompleted, "Sharing did not complete before its test deadline");
        task.GetAwaiter().GetResult();
    }
    private static IList Photos(PhotoBoothPage page) => Field<IList>(page, "_capturedPhotos");
    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, PrivateInstance).GetValue(instance);
    private static void Set(object instance, string name, object value) => instance.GetType().GetField(name, PrivateInstance).SetValue(instance, value);
    private static object Call(object instance, string name, params object[] args) => instance.GetType().GetMethod(name, PrivateInstance | BindingFlags.Public).Invoke(instance, args);
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Test(string name, Action action) { action(); _passed++; Console.WriteLine("PASS " + name); }
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
    private static string CreateVideo()
    {
        string path = Path.Combine(TempDir, "camera.avi");
        using var writer = new VideoWriter(path, VideoWriter.FourCC('M', 'J', 'P', 'G'), 30, new OpenCvSharp.Size(160, 120));
        Assert(writer.IsOpened(), "Cannot create synthetic camera fixture");
        using var image = new Mat(120, 160, MatType.CV_8UC3, new Scalar(30, 90, 150));
        for (int i = 0; i < 90; i++) writer.Write(image);
        return path;
    }
}
