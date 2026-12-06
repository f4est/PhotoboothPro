using System;

namespace UnifiedPhotoBooth
{
    internal static class PreviewFrameRate
    {
        // Zero leaves the camera's frame-rate setting alone; the screen can update up to 60 Hz.
        public static int Normalize(int fps) => fps is 0 or 15 or 24 or 25 or 30 or 50 or 60 ? fps : 30;

        public static int RefreshRate(int fps) => Normalize(fps) is 0 ? 60 : Normalize(fps);

        public static TimeSpan RefreshInterval(int fps) => TimeSpan.FromSeconds(1.0 / RefreshRate(fps));

        public static TimeSpan CaptureInterval(int previewFps, double recordingFps)
        {
            double recordingRate = double.IsFinite(recordingFps) && recordingFps > 0 ? recordingFps : 0;
            return TimeSpan.FromSeconds(1.0 / Math.Max(RefreshRate(previewFps), recordingRate));
        }
    }
}
