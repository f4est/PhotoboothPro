using System;
using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class CameraConfiguration
    {
        public static void ConfigurePhoto(VideoCapture camera)
        {
            ConfigurePhotoWithFrameRate(camera, SettingsWindow.AppSettings.PreviewFps);
        }

        public static void ConfigurePhotoWithFrameRate(VideoCapture camera, int previewFps)
        {
            bool configured = ConfigurePhotoProperties((property, value) => camera.Set(property, value), previewFps);
            if (!configured && PreviewFrameRate.Normalize(previewFps) != 30)
                ConfigurePhotoProperties((property, value) => camera.Set(property, value), 30);
        }

        internal static bool ConfigurePhotoProperties(Func<VideoCaptureProperties, double, bool> setProperty, int previewFps)
        {
            // OpenCV's DirectShow backend recreates the stream when dimensions or FPS change.
            // Those operations can discard the previous pixel format, so FourCC must be last.
            setProperty(VideoCaptureProperties.FrameWidth, 1920);
            setProperty(VideoCaptureProperties.FrameHeight, 1080);
            int fps = PreviewFrameRate.Normalize(previewFps);
            if (fps > 0) setProperty(VideoCaptureProperties.Fps, fps);
            return setProperty(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
        }

        public static void ConfigureVideo(VideoCapture camera)
        {
            int previewFps = PreviewFrameRate.Normalize(SettingsWindow.AppSettings.PreviewFps);
            if (previewFps == 0) return;
            // A low screen refresh rate must not reduce the frames available to the recorder.
            double sourceFps = Math.Max(previewFps, SettingsWindow.AppSettings.VideoFps);
            int format = (int)camera.Get(VideoCaptureProperties.FourCC);
            double originalFps = camera.Get(VideoCaptureProperties.Fps);
            if (!camera.Set(VideoCaptureProperties.Fps, sourceFps))
                camera.Set(VideoCaptureProperties.Fps, originalFps > 0 ? originalFps : 30);
            // Keep a negotiated webcam format if changing FPS reverted it to another format.
            // Some virtual cameras report a GUID rather than a FourCC; leave those to the driver.
            if (format > 0 && camera.Get(VideoCaptureProperties.FourCC) != format)
                camera.Set(VideoCaptureProperties.FourCC, format);
        }
    }
}
