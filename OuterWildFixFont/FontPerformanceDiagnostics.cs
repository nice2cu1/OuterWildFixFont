using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Profiling;

namespace OuterWildFixFont
{
    internal sealed class FontPerformanceDiagnostics
    {
        private const double ReportIntervalMs = 10000;
        private const float SlowFrameMs = 25f;
        private static readonly string[] OperationNames =
            { "startupFontLoad", "shipUiRefresh", "shipLogFontLoad", "legacyShipUiScan",
                "bundleOpenFile", "bundleOpenMemory", "bundleLoadFont", "fontValidation", "bundleUnload", "configure", "bundleWrite" };

        private readonly Action<string> _log;
        private readonly string _mode;
        private readonly bool _includeFontActivity;
        private readonly Timing[] _operations = new Timing[OperationNames.Length];
        private readonly FrameActivity[] _activity = { new FrameActivity(), new FrameActivity() };
        private readonly StringBuilder _slowFrameDetails = new StringBuilder();
        private int _gc0 = GC.CollectionCount(0);
        private int _gc1 = GC.CollectionCount(1);
        private int _gc2 = GC.CollectionCount(2);
        private readonly List<(string Name, Recorder Recorder)> _recorders =
            new List<(string Name, Recorder Recorder)>();
        private readonly FrameTiming[] _frameTimings = new FrameTiming[1];
        private string _previousScene;
        private InputMode _previousInputMode;
        private bool _previousFocus;
        private int _previousStateFrame = -1;
        private readonly bool _windows = Application.platform == RuntimePlatform.WindowsPlayer;
        private long _previousThreadCpu;
        private long _previousProcessCpu;
        private long _previousSample;
        private Timing _frames;
        private int _slowFrames;
        private int _sharedAtlasRebuilds;
        private int _reportFrame = -1;
        private double _reportLogMs;
        private long _windowStart = Stopwatch.GetTimestamp();

        internal enum Operation
        {
            StartupFontLoad,
            ShipUiRefresh,
            ShipLogFontLoad,
            LegacyShipUiScan,
            BundleOpenFile,
            BundleOpenMemory,
            BundleLoadFont,
            FontValidation,
            BundleUnload,
            Configure,
            BundleWrite
        }

        internal FontPerformanceDiagnostics(bool useShipUiFix, Action<string> log)
            : this(useShipUiFix ? "fixed" : "legacy", log, includeFontActivity: true)
        {
        }

        internal FontPerformanceDiagnostics(string mode, Action<string> log, bool includeFontActivity)
        {
            _log = log;
            _mode = mode;
            _includeFontActivity = includeFontActivity;
            _log($"enabled | mode={_mode} mod={typeof(FontPerformanceDiagnostics).Assembly.GetName().Version} game={Application.version} " +
                $"unity={Application.unityVersion} cpu={SystemInfo.processorType} gpu={SystemInfo.graphicsDeviceName} " +
                $"graphics={SystemInfo.graphicsDeviceType} | frameDiagnostics=4 | reports every 10s");
        }

        private void EnableProfiler()
        {
            var available = new List<string>();
            Sampler.GetNames(available);
            foreach (string name in new[] { "PlayerLoop", "FixedUpdate.PhysicsFixedUpdate", "Physics.Simulate",
                "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate", "Canvas.BuildBatch",
                "Canvas.SendWillRenderCanvases", "Camera.Render", "Gfx.WaitForPresentOnGfxThread",
                "Gfx.WaitForGfxCommandsFromMainThread", "WaitForTargetFPS", "GC.Collect",
                "Loading.ReadObject", "AssetBundle.LoadAsset", "AssetBundle.LoadFromMemory",
                "AssetBundle.Unload", "Font.CacheFontForText" })
            {
                if (!available.Contains(name)) continue;
                var recorder = Recorder.Get(name);
                if (!recorder.isValid) continue;
                recorder.enabled = true;
                _recorders.Add((name, recorder));
            }
            _log("Unity CPU markers (reported when available): " + string.Join(", ", _recorders.ConvertAll(entry => entry.Name)));
        }

        internal void Stop()
        {
            Report();
            foreach (var entry in _recorders) entry.Recorder.enabled = false;
        }

        internal Scope Measure(Operation operation) => new Scope(this, operation);

        internal void RecordSharedAtlasRebuild()
        {
            _sharedAtlasRebuilds++;
            GetActivity(Time.frameCount).AtlasRebuilds++;
        }

        internal void RecordConfigure() => GetActivity(Time.frameCount).ConfigureCalls++;

        private FrameActivity GetActivity(int frame)
        {
            var activity = _activity[frame & 1];
            if (activity.Frame != frame)
            {
                activity.Frame = frame;
                activity.AtlasRebuilds = 0;
                activity.ConfigureCalls = 0;
                Array.Clear(activity.Operations, 0, activity.Operations.Length);
            }

            return activity;
        }

        internal void SampleFrame()
        {
            int currentFrame = Time.frameCount;
            long sample = Stopwatch.GetTimestamp();
            long threadCpu = 0;
            long processCpu = 0;
            if (_windows)
            {
                GetThreadTimes(new IntPtr(-2), out _, out _, out long threadKernel, out long threadUser);
                GetProcessTimes(new IntPtr(-1), out _, out _, out long processKernel, out long processUser);
                threadCpu = threadKernel + threadUser;
                processCpu = processKernel + processUser;
            }
            if (_previousStateFrame == -1) EnableProfiler();
            string scene = SceneManager.GetActiveScene().name;
            InputMode inputMode = OWInput.GetInputMode();
            bool focused = Application.isFocused;
            FrameTimingManager.CaptureFrameTimings();
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            float milliseconds = Time.unscaledDeltaTime * 1000f;
            if (milliseconds > 0)
            {
                _frames.Add(milliseconds);
                if (milliseconds >= SlowFrameMs)
                {
                    _slowFrames++;
                    int frame = Time.frameCount - 1;
                    _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture,
                        "\n[" + (_includeFontActivity ? "FontPerfFrame" : "GamePerfFrame") + "] frame={0} ms={1:F2} sampleScene={2} sampleInputMode={3} sampleFocused={4} gc={5}/{6}/{7}",
                        frame, milliseconds, scene, inputMode,
                        focused, gc0 - _gc0, gc1 - _gc1, gc2 - _gc2);
                    if (_previousStateFrame == frame && _previousSample != 0)
                    {
                        _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture, " updateIntervalMs={0:F2}",
                            (sample - _previousSample) * 1000d / Stopwatch.Frequency);
                        if (threadCpu > 0 && _previousThreadCpu > 0 && processCpu > 0 && _previousProcessCpu > 0)
                            _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture, " windowsCpuMs(main/process)={0:F2}/{1:F2}",
                                (threadCpu - _previousThreadCpu) / 10000d, (processCpu - _previousProcessCpu) / 10000d);
                    }
                    if (_reportFrame == frame)
                        _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture, " diagnosticsLogMs={0:F2}", _reportLogMs);
                    if (_previousStateFrame == frame)
                        _slowFrameDetails.AppendFormat(" previousUpdate={0}/{1}/focused:{2}",
                            _previousScene, _previousInputMode, _previousFocus);
                    foreach (var entry in _recorders)
                    {
                        int blocks = entry.Recorder.sampleBlockCount;
                        if (blocks > 0)
                            _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture, " unityLatest:{0}={1}/{2:F2}ms",
                                entry.Name, blocks, entry.Recorder.elapsedNanoseconds / 1000000d);
                    }
                    if (FrameTimingManager.GetLatestTimings(1, _frameTimings) > 0)
                        _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture,
                            " latestAvailableTiming(cpu/gpu)={0:F2}/{1:F2}ms",
                            _frameTimings[0].cpuFrameTime, _frameTimings[0].gpuFrameTime);
                    if (_includeFontActivity)
                    {
                        var activity = GetActivity(frame);
                        _slowFrameDetails.AppendFormat(" configure={0} atlas={1}", activity.ConfigureCalls, activity.AtlasRebuilds);
                        for (int i = 0; i < OperationNames.Length; i++)
                        {
                            var timing = activity.Operations[i];
                            _slowFrameDetails.AppendFormat(CultureInfo.InvariantCulture,
                                " {0}={1}/{2:F2}ms(max={3:F2}ms)", OperationNames[i], timing.Count, timing.Total, timing.Max);
                        }
                    }
                }
            }

            _previousSample = sample;
            _previousThreadCpu = threadCpu;
            _previousProcessCpu = processCpu;
            _previousStateFrame = currentFrame;
            _previousScene = scene;
            _previousInputMode = inputMode;
            _previousFocus = focused;
            _gc0 = gc0;
            _gc1 = gc1;
            _gc2 = gc2;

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
                "fixedDeltaMs={7:F2} frames={8} avgMs={9:F2} maxMs={10:F2} framesOver25ms={11}",
                ElapsedMs(_windowStart) / 1000, SceneManager.GetActiveScene().name, Screen.width, Screen.height,
                Screen.currentResolution.refreshRate, QualitySettings.vSyncCount, Application.targetFrameRate,
                Time.fixedDeltaTime * 1000, _frames.Count, _frames.Average, _frames.Max, _slowFrames);

            if (_includeFontActivity)
            {
                line.Append(" sharedAtlasRebuilds=").Append(_sharedAtlasRebuilds);
                for (int i = 0; i < _operations.Length; i++)
                {
                    var timing = _operations[i];
                    line.AppendFormat(CultureInfo.InvariantCulture, " | {0}: count={1} totalMs={2:F2} maxMs={3:F2}",
                        OperationNames[i], timing.Count, timing.Total, timing.Max);
                }
            }

            line.Append(_slowFrameDetails);
            long logStart = Stopwatch.GetTimestamp();
            _log(line.ToString());
            _reportFrame = Time.frameCount;
            _reportLogMs = ElapsedMs(logStart);
            _slowFrameDetails.Clear();
            _windowStart = Stopwatch.GetTimestamp();
            _frames = default;
            _slowFrames = 0;
            _sharedAtlasRebuilds = 0;
            Array.Clear(_operations, 0, _operations.Length);
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        private static double ElapsedMs(long start) =>
            (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

        internal readonly struct Scope : IDisposable
        {
            private readonly FontPerformanceDiagnostics _owner;
            private readonly Operation _operation;
            private readonly long _start;
            private readonly int _frame;

            internal Scope(FontPerformanceDiagnostics owner, Operation operation)
            {
                _owner = owner;
                _operation = operation;
                _start = Stopwatch.GetTimestamp();
                _frame = Time.frameCount;
            }

            public void Dispose()
            {
                if (_owner == null) return;
                double elapsed = ElapsedMs(_start);
                _owner._operations[(int)_operation].Add(elapsed);
                _owner.GetActivity(_frame).Operations[(int)_operation].Add(elapsed);
            }
        }

        private sealed class FrameActivity
        {
            internal int Frame = -1;
            internal int AtlasRebuilds;
            internal int ConfigureCalls;
            internal readonly Timing[] Operations = new Timing[OperationNames.Length];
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
