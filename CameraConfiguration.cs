using OpenCvSharp;

namespace UnifiedPhotoBooth
{
    internal static class CameraConfiguration
    {
        public static void ConfigurePhoto(VideoCapture camera)
        {
            // Compressed USB transport permits full HD at normal preview rates on many webcams.
            // Unsupported requests are ignored by DirectShow, including virtual DSLR cameras.
            camera.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
            camera.Set(VideoCaptureProperties.FrameWidth, 1920);
            camera.Set(VideoCaptureProperties.FrameHeight, 1080);
            camera.Set(VideoCaptureProperties.Fps, 30);
        }
    }
}
