using System;
using System.Threading;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;

namespace UnifiedPhotoBooth
{
    // One pending image keeps rendering latency bounded when the UI is busy.
    internal sealed class PreviewFrameBuffer
    {
        private BitmapSource _latest;

        public void Publish(Mat frame)
        {
            double scale = Math.Min(1.0, 960.0 / Math.Max(frame.Width, frame.Height));
            if (scale < 1.0)
            {
                using var resized = new Mat();
                Cv2.Resize(frame, resized, new Size(Math.Max(1, (int)(frame.Width * scale)),
                    Math.Max(1, (int)(frame.Height * scale))), 0, 0, InterpolationFlags.Area);
                Store(resized);
            }
            else Store(frame);
        }

        public void PublishPhoto(Mat frame, ImageProcessingMode mode)
        {
            var settings = SettingsWindow.AppSettings;
            var area = PhotoLayout.PhotoAreas(settings, settings.PhotoCount)[0];
            PublishPhotoArea(frame, mode, area);
        }

        public void PublishPhotoArea(Mat frame, ImageProcessingMode mode, Rect area)
        {
            using var preview = PhotoImageProcessor.Preview(frame, area, mode);
            Store(preview);
        }

        private void Store(Mat frame)
        {
            var bitmap = BitmapSourceConverter.ToBitmapSource(frame);
            bitmap.Freeze();
            Interlocked.Exchange(ref _latest, bitmap);
        }

        public BitmapSource TakeLatest() => Interlocked.Exchange(ref _latest, null);
        public void Clear() => Interlocked.Exchange(ref _latest, null);
    }
}
