using OuterWildFixFont;
using OWML.Common;
using OWML.ModHelper;

namespace OuterWildsPerformanceMonitor
{
    public sealed class PerformanceMonitor : ModBehaviour
    {
        private FontPerformanceDiagnostics _diagnostics;

        private void Start()
        {
            _diagnostics = new FontPerformanceDiagnostics("standalone",
                message => ModHelper.Console.WriteLine($"[GamePerf] {message}", MessageType.Info),
                includeFontActivity: false);
        }

        private void Update() => _diagnostics?.SampleFrame();

        private void OnDestroy() => _diagnostics?.Stop();
    }
}
