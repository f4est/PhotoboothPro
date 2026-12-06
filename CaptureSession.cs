using System;
using System.Threading;

namespace UnifiedPhotoBooth
{
    // Each start owns a token. Reset, navigation and settings invalidate all pending work.
    internal sealed class CaptureSession : IDisposable
    {
        private CancellationTokenSource _source;
        public bool IsActive => _source != null;
        public CancellationToken Token => _source?.Token ?? new CancellationToken(true);

        public CancellationToken Start()
        {
            Cancel();
            _source = new CancellationTokenSource();
            return _source.Token;
        }

        public void Cancel()
        {
            var source = _source;
            _source = null;
            source?.Cancel();
            source?.Dispose();
        }

        public void Dispose() => Cancel();
    }
}
