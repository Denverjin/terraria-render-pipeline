using System;
using System.Diagnostics;

namespace RenderPipeline.Diagnostics
{
    public enum ProfileSection
    {
        SnapshotCapture = 0,
        PreDrawHooks = 1,
        VanillaDoDraw = 2,
        LightingStage = 3,
        CustomPasses = 4,
        ProfilerHud = 5,
        ChunkTileDraw = 6,
        EntityInterpolation = 7,
        PostProcess = 8,
        Count = 9
    }

    /// <summary>
    /// Zero-allocation circular frame profiler tracking display FPS, 60 Hz logic TPS,
    /// 1% low frame time, and per-section microsecond EMAs for the HUD overlay.
    /// </summary>
    public sealed class FrameProfiler
    {
        public const int HistoryCapacity = 240;

        private readonly float[] _frameTimeMs = new float[HistoryCapacity];
        private readonly bool[] _wasLogicTick = new bool[HistoryCapacity];
        private readonly float[] _scratchSort = new float[HistoryCapacity];
        private readonly double[] _sectionUsEma = new double[(int)ProfileSection.Count];

        private int _head;
        private int _count;
        private int _framesInSecond;
        private int _ticksInSecond;
        private long _secondStartStamp = Stopwatch.GetTimestamp();

        public float DisplayFps { get; private set; }
        public float LogicTps { get; private set; }
        public float AvgFrameMs { get; private set; }
        public float OnePercentLowMs { get; private set; }
        public float PeakFrameMs { get; private set; }
        public int SampleCount => _count;

        public void Reset()
        {
            Array.Clear(_frameTimeMs, 0, _frameTimeMs.Length);
            Array.Clear(_wasLogicTick, 0, _wasLogicTick.Length);
            Array.Clear(_sectionUsEma, 0, _sectionUsEma.Length);
            _head = 0;
            _count = 0;
            _framesInSecond = 0;
            _ticksInSecond = 0;
            _secondStartStamp = Stopwatch.GetTimestamp();
            DisplayFps = 0f;
            LogicTps = 0f;
            AvgFrameMs = 0f;
            OnePercentLowMs = 0f;
            PeakFrameMs = 0f;
        }

        public void RecordFrame(double frameMs, bool wasLogicTick)
        {
            float clampedMs = (float)Math.Max(0.0, Math.Min(250.0, frameMs));
            _frameTimeMs[_head] = clampedMs;
            _wasLogicTick[_head] = wasLogicTick;
            _head = (_head + 1) % HistoryCapacity;
            if (_count < HistoryCapacity)
                _count++;

            _framesInSecond++;
            if (wasLogicTick)
                _ticksInSecond++;

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _secondStartStamp) / (double)Stopwatch.Frequency;
            if (elapsedSec >= 0.5)
            {
                DisplayFps = (float)(_framesInSecond / elapsedSec);
                LogicTps = (float)(_ticksInSecond / elapsedSec);
                _framesInSecond = 0;
                _ticksInSecond = 0;
                _secondStartStamp = now;
                RecomputeStats();
            }
        }

        public void RecordSectionMicroseconds(ProfileSection section, double microseconds)
        {
            int idx = (int)section;
            double current = _sectionUsEma[idx];
            _sectionUsEma[idx] = current <= 0.0 ? microseconds : (current * 0.90 + microseconds * 0.10);
        }

        public double GetSectionMicroseconds(ProfileSection section) => _sectionUsEma[(int)section];

        /// <summary>
        /// Read historical samples from oldest (offset=0) to newest (offset=SampleCount-1).
        /// </summary>
        public float GetHistoryFrameMs(int offset, out bool isLogicTick)
        {
            int start = _count < HistoryCapacity ? 0 : _head;
            int idx = (start + offset) % HistoryCapacity;
            isLogicTick = _wasLogicTick[idx];
            return _frameTimeMs[idx];
        }

        private void RecomputeStats()
        {
            if (_count == 0) return;

            double sum = 0.0;
            for (int i = 0; i < _count; i++)
            {
                float v = _frameTimeMs[i];
                _scratchSort[i] = v;
                sum += v;
            }
            AvgFrameMs = (float)(sum / _count);

            Array.Sort(_scratchSort, 0, _count);
            int p99Index = Math.Min(_count - 1, Math.Max(0, (int)(_count * 0.99)));
            OnePercentLowMs = _scratchSort[p99Index];
            PeakFrameMs = _scratchSort[_count - 1];
        }
    }
}
