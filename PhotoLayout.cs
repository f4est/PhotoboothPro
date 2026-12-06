using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class PhotoLayout
    {
        public static bool ValidSize(int width, int height) => width >= 100 && height >= 100 &&
            width <= 8000 && height <= 8000 && (long)width * height <= 36000000;

        public static string NormalizeOrientation(string orientation) =>
            orientation is "Print" or "Portrait" or "Landscape" or "Dimensions" ? orientation : "Print";

        public static Size OutputSize(AppSettings settings)
        {
            int width = settings.PhotoOutputWidth;
            int height = settings.PhotoOutputHeight;
            if (!ValidSize(width, height)) { width = 1200; height = 1800; }
            string orientation = NormalizeOrientation(settings.PhotoOutputOrientation);
            if (orientation == "Print")
                orientation = settings.PrintOrientation == "Альбом" ? "Landscape" :
                    settings.PrintOrientation == "Портрет" ? "Portrait" : "Dimensions";
            return orientation switch
            {
                "Landscape" => new Size(Math.Max(width, height), Math.Min(width, height)),
                "Portrait" => new Size(Math.Min(width, height), Math.Max(width, height)),
                _ => new Size(width, height)
            };
        }

        public static bool HasTemplate(AppSettings settings) =>
            !string.IsNullOrEmpty(settings.FrameTemplatePath) && File.Exists(settings.FrameTemplatePath);

        public static IReadOnlyList<Rect> PhotoAreas(AppSettings settings, int count)
        {
            var size = OutputSize(settings);
            if (!HasTemplate(settings)) return DefaultAreas(size, count);
            if (settings.PhotoPositions == null || settings.PhotoPositions.Count < count)
                throw new InvalidOperationException("В шаблоне недостаточно областей для выбранного количества фотографий.");
            double scaleX = (double)size.Width / Math.Max(1, settings.PhotoLayoutWidth);
            double scaleY = (double)size.Height / Math.Max(1, settings.PhotoLayoutHeight);
            return settings.PhotoPositions.Take(count).Select(p =>
            {
                if (p == null || !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                    !double.IsFinite(p.Width) || !double.IsFinite(p.Height) || p.Width <= 0 || p.Height <= 0)
                    throw new InvalidOperationException("Некорректная область фотографии в шаблоне.");
                int x = (int)Math.Clamp(p.X * scaleX, 0, size.Width - 1);
                int y = (int)Math.Clamp(p.Y * scaleY, 0, size.Height - 1);
                return new Rect(x, y, (int)Math.Clamp(p.Width * scaleX, 1, size.Width - x),
                    (int)Math.Clamp(p.Height * scaleY, 1, size.Height - y));
            }).ToArray();
        }

        public static IReadOnlyList<Rect> DefaultAreas(Size size, int count)
        {
            count = Math.Clamp(count, 1, 4);
            bool transpose = size.Width > size.Height && count is 2 or 3;
            int width = transpose ? size.Height : size.Width;
            int height = transpose ? size.Width : size.Height;
            const int margin = 10;
            var areas = new List<Rect>();
            if (count == 1) areas.Add(new Rect(margin, margin, width - 2 * margin, height - 2 * margin));
            else if (count == 2)
            {
                int h = (height - 3 * margin) / 2;
                for (int i = 0; i < 2; i++) areas.Add(new Rect(margin, margin + i * (h + margin), width - 2 * margin, h));
            }
            else
            {
                int w = (width - 3 * margin) / 2;
                int h = (height - 3 * margin) / 2;
                for (int i = 0; i < count; i++)
                    areas.Add(count == 3 && i == 2
                        ? new Rect(margin, h + 2 * margin, width - 2 * margin, h)
                        : new Rect(margin + (i % 2) * (w + margin), margin + (i / 2) * (h + margin), w, h));
            }
            return transpose ? areas.Select(r => new Rect(r.Y, r.X, r.Height, r.Width)).ToArray() : areas;
        }

        public static TextElement OutputText(AppSettings settings, TextElement source)
        {
            var size = OutputSize(settings);
            double scaleX = (double)size.Width / Math.Max(1, settings.PhotoLayoutWidth);
            double scaleY = (double)size.Height / Math.Max(1, settings.PhotoLayoutHeight);
            return new TextElement(source.Type, source.X * scaleX, source.Y * scaleY,
                source.FontSize * Math.Min(scaleX, scaleY), source.FontFamily)
            {
                Enabled = source.Enabled, Text = source.Text, FontColor = source.FontColor,
                IsBold = source.IsBold, IsItalic = source.IsItalic, IsUnderline = source.IsUnderline
            };
        }

        public static void AdaptEditorCoordinates(AppSettings settings)
        {
            var size = OutputSize(settings);
            double scaleX = (double)size.Width / Math.Max(1, settings.PhotoLayoutWidth);
            double scaleY = (double)size.Height / Math.Max(1, settings.PhotoLayoutHeight);
            foreach (var p in settings.PhotoPositions ?? new List<PhotoPosition>())
            {
                if (p == null) continue;
                p.X *= scaleX; p.Y *= scaleY; p.Width *= scaleX; p.Height *= scaleY;
            }
            foreach (var text in settings.TextElements ?? new List<TextElement>())
            {
                if (text == null) continue;
                text.X *= scaleX; text.Y *= scaleY; text.FontSize *= Math.Min(scaleX, scaleY);
            }
            settings.PhotoLayoutWidth = size.Width;
            settings.PhotoLayoutHeight = size.Height;
        }
    }
}
