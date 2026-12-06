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
                foreach (var entry in new[] { (Name: "Previous processing (1800x1200)", Action: legacy), (Name: "Optimized processing (900x600)", Action: optimized) })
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
            Test("Invalid saved device and capture settings are normalized", () =>
            {
                var settings = new AppSettings { CameraIndex = -1, PhotoCount = 100, VideoFps = double.NaN, TextElements = null };
                typeof(SettingsManager).GetMethod("ValidateSettings", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { settings });
                Assert(settings.CameraIndex == 0 && settings.PhotoCount == 4 && settings.VideoFps == 30 && settings.TextElements != null, "Invalid settings survived validation");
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
    private static GoogleDriveService OfflineDrive() => (GoogleDriveService)RuntimeHelpers.GetUninitializedObject(typeof(GoogleDriveService));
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
