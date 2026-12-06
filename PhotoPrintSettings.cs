using System;
using System.Printing;

namespace UnifiedPhotoBooth
{
    internal static class PhotoPrintSettings
    {
        public static void Apply(PrintTicket ticket, AppSettings settings, int imageWidth, int imageHeight)
        {
            bool landscape = settings.PrintOrientation == "Альбом" ||
                (settings.PrintOrientation != "Портрет" && imageWidth > imageHeight);
            double shortCm = Math.Min(settings.PrintWidth, settings.PrintHeight);
            double longCm = Math.Max(settings.PrintWidth, settings.PrintHeight);
            var stock = settings.PaperPreset switch
            {
                "4x6" or "6x4" => (Width: 4 * 96.0, Height: 6 * 96.0),
                "5x3.5" or "PR 3.5x5" => (Width: 3.5 * 96.0, Height: 5 * 96.0),
                "5x5" => (Width: 5 * 96.0, Height: 5 * 96.0),
                "5x7" => (Width: 5 * 96.0, Height: 7 * 96.0),
                "6x8" => (Width: 6 * 96.0, Height: 8 * 96.0),
                "6x6" => (Width: 6 * 96.0, Height: 6 * 96.0),
                "PR 4x6 x 2" => (Width: 4 * 96.0, Height: 12 * 96.0),
                _ => (Width: shortCm * 96.0 / 2.54, Height: longCm * 96.0 / 2.54)
            };
            // PageMediaSize describes paper stock. PageOrientation rotates it exactly once.
            ticket.PageMediaSize = settings.PaperPreset == "PR 4x6"
                ? new PageMediaSize(PageMediaSizeName.NorthAmerica4x6)
                : new PageMediaSize(stock.Width, stock.Height);
            ticket.PageOrientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
            int dpi = settings.PrintDpi > 0 ? settings.PrintDpi : 300;
            ticket.PageResolution = new PageResolution(dpi, dpi);
            ticket.CopyCount = 1;
            if (settings.PaperPreset == "PR 4x6")
            {
                ticket.OutputColor = OutputColor.Color;
                ticket.InputBin = InputBin.AutoSelect;
            }
            if (settings.PrintStretchFull) ticket.PageBorderless = PageBorderless.Borderless;
        }
    }
}
