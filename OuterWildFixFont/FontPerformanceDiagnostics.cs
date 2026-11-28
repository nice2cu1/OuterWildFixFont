using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OuterWildFixFont
{
    internal sealed class FontPerformanceDiagnostics
    {
        private const double ReportIntervalMs = 10000;
        private const float SlowFrameMs = 25f;
        private static readonly string[] OperationNames =
            { "startupFontLoad", "shipUiRefresh", "shipLogFontLoad", "legacyShipUiScan" };

        private readonly Action<string> _log;
        private readonly string _mode;
        private readonly Timing[] _operations = new Timing[OperationNames.Length];
        private Timing _frames;
        private int _slowFrames;
        private int _sharedAtlasRebuilds;
        private int _skipThroughFrame;
        private long _windowStart = Stopwatch.GetTimestamp();

        internal enum Operation
        {
            StartupFontLoad,
            ShipUiRefresh,
            ShipLogFontLoad,
            LegacyShipUiScan
        }

        internal FontPerformanceDiagnostics(bool useShipUiFix, Action<string> log)
        {
            _log = log;
            _mode = useShipUiFix ? "fixed" : "legacy";
            _skipThroughFrame = Time.frameCount;
            _log($"enabled | mode={_mode} mod={typeof(OuterWildFixFont).Assembly.GetName().Version} game={Application.version} " +
                $"unity={Application.unityVersion} cpu={SystemInfo.processorType} gpu={SystemInfo.graphicsDeviceName} " +
                $"graphics={SystemInfo.graphicsDeviceType} | reports every 10s");
        }

        internal Scope Measure(Operation operation) => new Scope(this, operation);

        internal void RecordSharedAtlasRebuild() => _sharedAtlasRebuilds++;

        internal void SampleFrame()
        {
            // Skip the frame immediately following a diagnostic log, which includes the log's own cost.
            if (Time.frameCount <= _skipThroughFrame) return;
            float milliseconds = Time.unscaledDeltaTime * 1000f;
            if (milliseconds > 0)
            {
                _frames.Add(milliseconds);
                if (milliseconds >= SlowFrameMs) _slowFrames++;
            }

            if (ElapsedMs(_windowStart) >= ReportIntervalMs) Report();
        }

        internal void Report()
        {
            if (_frames.Count == 0 && _sharedAtlasRebuilds == 0 &&
                Array.TrueForAll(_operations, timing => timing.Count == 0)) return;

            var line = new StringBuilder();
            line.Append("mode=").Append(_mode).Append(' ');
            line.AppendFormat(CultureInfo.InvariantCulture,
                "window={0:F1}s scene={1} resolution={2}x{3}@{4} vsync={5} targetFps={6} " +
                "fixedDeltaMs={7:F2} frames={8} avgMs={9:F2} maxMs={10:F2} framesOver25ms={11} sharedAtlasRebuilds={12}",
                ElapsedMs(_windowStart) / 1000, SceneManager.GetActiveScene().name, Screen.width, Screen.height,
                Screen.currentResolution.refreshRate, QualitySettings.vSyncCount, Application.targetFrameRate,
                Time.fixedDeltaTime * 1000, _frames.Count, _frames.Average, _frames.Max, _slowFrames, _sharedAtlasRebuilds);

            for (int i = 0; i < _operations.Length; i++)
            {
                var timing = _operations[i];
                line.AppendFormat(CultureInfo.InvariantCulture, " | {0}: count={1} totalMs={2:F2} maxMs={3:F2}",
                    OperationNames[i], timing.Count, timing.Total, timing.Max);
            }

            _log(line.ToString());
            _skipThroughFrame = Time.frameCount + 1;
            _windowStart = Stopwatch.GetTimestamp();
            _frames = default;
            _slowFrames = 0;
            _sharedAtlasRebuilds = 0;
            Array.Clear(_operations, 0, _operations.Length);
        }

        private static double ElapsedMs(long start) =>
            (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

        internal readonly struct Scope : IDisposable
        {
            private readonly FontPerformanceDiagnostics _owner;
            private readonly Operation _operation;
            private readonly long _start;

            internal Scope(FontPerformanceDiagnostics owner, Operation operation)
            {
                _owner = owner;
                _operation = operation;
                _start = Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (_owner != null) _owner._operations[(int)_operation].Add(ElapsedMs(_start));
            }
        }

        private struct Timing
        {
            internal int Count;
            internal double Total;
            internal double Max;
            internal double Average => Count == 0 ? 0 : Total / Count;

            internal void Add(double milliseconds)
            {
                Count++;
                Total += milliseconds;
                Max = Math.Max(Max, milliseconds);
            }
        }
    }
}
