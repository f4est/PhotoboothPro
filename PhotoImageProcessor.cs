using System;
using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class PhotoImageProcessor
    {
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
                    double ratio = (double)width / height;
                    int cropWidth = Math.Clamp((int)Math.Round(source.Height * ratio), 1, source.Width);
                    int cropHeight = Math.Clamp((int)Math.Round(source.Width / ratio), 1, source.Height);
                    using var cropped = new Mat(source, new Rect((source.Width - cropWidth) / 2, (source.Height - cropHeight) / 2, cropWidth, cropHeight));
                    Cv2.Resize(cropped, result, new Size(width, height));
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
    }
}
