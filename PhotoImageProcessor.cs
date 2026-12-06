using System;
using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class PhotoImageProcessor
    {
        public static Rect CropBounds(Mat source, int targetWidth, int targetHeight)
        {
            double ratio = (double)targetWidth / targetHeight;
            int width = Math.Clamp((int)Math.Round(source.Height * ratio), 1, source.Width);
            int height = Math.Clamp((int)Math.Round(source.Width / ratio), 1, source.Height);
            return new Rect((source.Width - width) / 2, (source.Height - height) / 2, width, height);
        }

        public static Mat Preview(Mat source, Rect area, ImageProcessingMode mode)
        {
            double scale = Math.Min(1.0, 900.0 / Math.Max(area.Width, area.Height));
            int width = Math.Max(1, (int)Math.Round(area.Width * scale));
            int height = Math.Max(1, (int)Math.Round(area.Height * scale));
            if (mode != ImageProcessingMode.Crop) return Resize(source, width, height, mode);
            using var cropped = new Mat(source, CropBounds(source, area.Width, area.Height));
            var result = new Mat();
            try { Cv2.Resize(cropped, result, new Size(width, height)); return result; }
            catch { result.Dispose(); throw; }
        }

        public static Mat Resize(Mat source, int width, int height, ImageProcessingMode mode)
        {
            if (source == null || source.Empty()) throw new ArgumentException("Пустое изображение.", nameof(source));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            var result = new Mat();
            try
            {
                if (mode == ImageProcessingMode.Stretch)
                {
                    Cv2.Resize(source, result, new Size(width, height));
                }
                else if (mode == ImageProcessingMode.Scale)
                {
                    double scale = Math.Min((double)width / source.Width, (double)height / source.Height);
                    int scaledWidth = Math.Clamp((int)Math.Round(source.Width * scale), 1, width);
                    int scaledHeight = Math.Clamp((int)Math.Round(source.Height * scale), 1, height);
                    result.Create(height, width, source.Type());
                    result.SetTo(Scalar.Black);
                    using var resized = new Mat();
                    Cv2.Resize(source, resized, new Size(scaledWidth, scaledHeight));
                    using var destination = new Mat(result, new Rect((width - scaledWidth) / 2, (height - scaledHeight) / 2, scaledWidth, scaledHeight));
                    resized.CopyTo(destination);
                }
                else
                {
                    using var cropped = new Mat(source, CropBounds(source, width, height));
                    Cv2.Resize(cropped, result, new Size(width, height));
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
    }
}
