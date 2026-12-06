using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace UnifiedPhotoBooth
{
    internal static class ExternalProcess
    {
        public static string Wait(Process process, int timeoutMilliseconds)
        {
            // Drain stderr while waiting: a full pipe must not block FFmpeg or defeat the timeout.
            Task<string> error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException("Превышено время ожидания обработки видео.");
            }
            return error.GetAwaiter().GetResult();
        }
    }
}
