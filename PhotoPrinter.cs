using System;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UnifiedPhotoBooth
{
    internal sealed class PreparedPhotoPrint
    {
        public PrintTicket Ticket { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public Rect ImageableArea { get; set; }
    }

    internal static class PhotoPrinter
    {
        public static PreparedPhotoPrint Prepare(PrintQueue queue, AppSettings settings, int imageWidth, int imageHeight)
        {
            var baseline = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? new PrintTicket();
            var requested = baseline.Clone();
            PhotoPrintSettings.Apply(requested, settings, imageWidth, imageHeight);
            double expectedShort = Math.Min(requested.PageMediaSize.Width ?? 384, requested.PageMediaSize.Height ?? 576);
            double expectedLong = Math.Max(requested.PageMediaSize.Width ?? 384, requested.PageMediaSize.Height ?? 576);
            bool landscape = settings.PrintOrientation == "Альбом" ||
                (settings.PrintOrientation != "Портрет" && imageWidth > imageHeight);
            var ticket = queue.MergeAndValidatePrintTicket(baseline, requested).ValidatedPrintTicket;
            var capabilities = queue.GetPrintCapabilities(ticket);
            double width = capabilities.OrientedPageMediaWidth ?? ticket.PageMediaSize?.Width ?? 0;
            double height = capabilities.OrientedPageMediaHeight ?? ticket.PageMediaSize?.Height ?? 0;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("Драйвер не сообщил размер страницы для печати.");

            // Some photo drivers define their native paper stock as landscape. Use the resulting
            // page geometry, rather than assuming that PageOrientation.Landscape is always wide.
            if ((width > height) != landscape && Math.Abs(width - height) > 1)
            {
                ticket.PageOrientation = ticket.PageOrientation == PageOrientation.Landscape
                    ? PageOrientation.Portrait : PageOrientation.Landscape;
                ticket = queue.MergeAndValidatePrintTicket(baseline, ticket).ValidatedPrintTicket;
                capabilities = queue.GetPrintCapabilities(ticket);
                width = capabilities.OrientedPageMediaWidth ?? ticket.PageMediaSize.Width ?? 0;
                height = capabilities.OrientedPageMediaHeight ?? ticket.PageMediaSize.Height ?? 0;
            }
            const double tolerance = 6 * 96.0 / 25.4; // Allow a photo driver's borderless overscan.
            if (Math.Abs(Math.Min(width, height) - expectedShort) > tolerance ||
                Math.Abs(Math.Max(width, height) - expectedLong) > tolerance)
                throw new InvalidOperationException("Драйвер заменил выбранный размер бумаги другим. Проверьте формат в свойствах принтера и настройках приложения; задание не отправлено.");
            if ((width > height) != landscape && Math.Abs(width - height) > 1)
                throw new InvalidOperationException("Драйвер не применил выбранную ориентацию. Проверьте свойства принтера; задание не отправлено.");
            var area = capabilities.PageImageableArea;
            return new PreparedPhotoPrint
            {
                Ticket = ticket, Width = width, Height = height,
                ImageableArea = area == null ? new Rect(0, 0, width, height) :
                    new Rect(area.OriginWidth, area.OriginHeight, area.ExtentWidth, area.ExtentHeight)
            };
        }

        public static FixedPage CreatePage(BitmapSource image, PreparedPhotoPrint print, AppSettings settings)
        {
            var page = new FixedPage { Width = print.Width, Height = print.Height, Background = Brushes.White, ClipToBounds = true };
            Rect area = settings.PrintStretchFull ? new Rect(0, 0, print.Width, print.Height) : print.ImageableArea;
            var frame = new Grid { Width = area.Width, Height = area.Height, ClipToBounds = true };
            var photo = new Image
            {
                Source = image,
                Stretch = settings.PrintStretchFull || settings.PrintProcessingMode == ImageProcessingMode.Stretch ? Stretch.Fill :
                    settings.PrintProcessingMode == ImageProcessingMode.Crop ? Stretch.UniformToFill : Stretch.Uniform
            };
            frame.Children.Add(photo);
            FixedPage.SetLeft(frame, area.X);
            FixedPage.SetTop(frame, area.Y);
            page.Children.Add(frame);
            page.Measure(new Size(print.Width, print.Height));
            page.Arrange(new Rect(0, 0, print.Width, print.Height));
            page.UpdateLayout();
            return page;
        }

        public static void Print(string imagePath, AppSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.SelectedPrinter))
                throw new InvalidOperationException("Выберите установленный принтер в настройках приложения.");
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            using var server = new PrintServer();
            using var queue = new PrintQueue(server, settings.SelectedPrinter);
            var prepared = Prepare(queue, settings, bitmap.PixelWidth, bitmap.PixelHeight);
            var dialog = new PrintDialog { PrintQueue = queue, PrintTicket = prepared.Ticket };
            dialog.PrintVisual(CreatePage(bitmap, prepared, settings), "Печать фотографии");
        }
    }
}
