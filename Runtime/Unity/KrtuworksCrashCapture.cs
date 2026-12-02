#nullable enable
using System.Threading.Tasks;
using Krtuworks.Internal;
using UnityEngine.Scripting;

namespace Krtuworks.Unity
{
    /// <summary>The frame being shown, as the pictures of a crash report: the screenshot (at most 1920 pixels) and the small frames of the sequence (at most 640).</summary>
    [Preserve]
    internal sealed class UnityCrashCapture : ICrashCapture
    {
        const int ScreenshotEdge = 1920;
        const int FrameEdge = 640;

        public Task<byte[]?> ScreenshotAsync() => KrtuworksRunner.CaptureScaled(ScreenshotEdge, 80);

        public Task<byte[]?> FrameAsync() => KrtuworksRunner.CaptureScaled(FrameEdge, 60);
    }
}
