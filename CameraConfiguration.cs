using System;
using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class CameraConfiguration
    {
        public static void ConfigurePhoto(VideoCapture camera)
        {
            ConfigurePhotoProperties((property, value) => camera.Set(property, value));
        }

        internal static void ConfigurePhotoProperties(Func<VideoCaptureProperties, double, bool> setProperty)
        {
            // OpenCV's DirectShow backend recreates the stream when dimensions or FPS change.
            // Those operations can discard the previous pixel format, so FourCC must be last.
            setProperty(VideoCaptureProperties.FrameWidth, 1920);
            setProperty(VideoCaptureProperties.FrameHeight, 1080);
            setProperty(VideoCaptureProperties.Fps, 30);
            setProperty(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
        }
    }
}
